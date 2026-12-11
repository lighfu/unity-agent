using System;
using System.IO;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// ディスク上の .NET アセンブリから MVID (Module 表 1 行目の GUID) だけを読む。
    ///
    /// Assembly.Load* は使わない。読み込むとドメインに旧版と新版が並び、型の解決が壊れる。
    /// System.Reflection.Metadata は Editor の asmdef が参照していないので、PE / メタデータの
    /// ヘッダーを ECMA-335 II.24-25 のとおりに最小限だけ辿る。PE32 と PE32+ (R2R を含む)、
    /// #~ と #- の両方のテーブルストリームを扱う。
    ///
    /// Unity に依存しない (System と System.IO だけ)。回帰テストのハーネスが直接リンクする。
    /// 失敗はすべて false と短い理由で返し、例外は投げない。Unity が DLL を書き換えている最中に
    /// 読むこともあるので、FileShare.ReadWrite | Delete で開き、読めなければ「読めない」とだけ言う。
    /// </summary>
    internal static class AssemblyMvidReader
    {
        const uint MetadataSignature = 0x424A5342;   // "BSJB"
        const int CliHeaderDirectoryIndex = 14;
        const int MaxSections = 96;
        const int MaxStreams = 16;

        internal static bool TryReadMvid(string path, out Guid mvid, out string error)
        {
            mvid = Guid.Empty;
            error = null;
            if (string.IsNullOrEmpty(path))
            {
                error = "no path";
                return false;
            }

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var br = new BinaryReader(fs))
                {
                    return TryRead(fs, br, out mvid, out error);
                }
            }
            catch (FileNotFoundException) { error = "no file"; }
            catch (DirectoryNotFoundException) { error = "no file"; }
            catch (EndOfStreamException) { error = "truncated"; }
            catch (IOException ex) { error = "IO error: " + ex.Message; }
            catch (UnauthorizedAccessException ex) { error = "access denied: " + ex.Message; }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
            mvid = Guid.Empty;
            return false;
        }

        static bool TryRead(FileStream fs, BinaryReader br, out Guid mvid, out string error)
        {
            mvid = Guid.Empty;
            long length = fs.Length;

            // DOS header
            if (length < 0x40 || ReadU16(fs, br, 0) != 0x5A4D) return Fail("not a PE file", out error);
            long peOffset = ReadU32(fs, br, 0x3C);
            if (peOffset <= 0 || peOffset + 24 > length) return Fail("not a PE file", out error);
            if (ReadU32(fs, br, peOffset) != 0x00004550) return Fail("not a PE file", out error);

            // COFF header (20 bytes after the signature)
            long coff = peOffset + 4;
            int sectionCount = ReadU16(fs, br, coff + 2);
            int optionalHeaderSize = ReadU16(fs, br, coff + 16);
            long optional = coff + 20;
            if (sectionCount == 0 || sectionCount > MaxSections) return Fail("not a PE file", out error);
            if (optional + optionalHeaderSize > length) return Fail("truncated", out error);

            int magic = optionalHeaderSize >= 2 ? ReadU16(fs, br, optional) : 0;
            int directoriesAt;
            if (magic == 0x10B) directoriesAt = 96;        // PE32
            else if (magic == 0x20B) directoriesAt = 112;  // PE32+
            else return Fail("not a PE file", out error);

            // NumberOfRvaAndSizes sits just before the directories.
            if (optionalHeaderSize < directoriesAt) return Fail("no CLI header", out error);
            uint directoryCount = ReadU32(fs, br, optional + directoriesAt - 4);
            long cliEntry = optional + directoriesAt + CliHeaderDirectoryIndex * 8;
            if (directoryCount <= CliHeaderDirectoryIndex || cliEntry + 8 > optional + optionalHeaderSize)
                return Fail("no CLI header", out error);
            uint cliRva = ReadU32(fs, br, cliEntry);
            uint cliSize = ReadU32(fs, br, cliEntry + 4);
            if (cliRva == 0 || cliSize < 16) return Fail("no CLI header", out error);

            long sectionTable = optional + optionalHeaderSize;
            if (sectionTable + (long)sectionCount * 40 > length) return Fail("truncated", out error);
            var sections = new Section[sectionCount];
            for (int i = 0; i < sectionCount; i++)
            {
                long entry = sectionTable + i * 40L;
                sections[i] = new Section
                {
                    VirtualSize = ReadU32(fs, br, entry + 8),
                    VirtualAddress = ReadU32(fs, br, entry + 12),
                    RawSize = ReadU32(fs, br, entry + 16),
                    RawPointer = ReadU32(fs, br, entry + 20),
                };
            }

            // CLI header (cor20): MetaData directory at +8
            if (!TryMap(sections, cliRva, 16, length, out long cor20)) return Fail("no CLI header", out error);
            uint metadataRva = ReadU32(fs, br, cor20 + 8);
            uint metadataSize = ReadU32(fs, br, cor20 + 12);
            if (metadataRva == 0 || metadataSize < 16) return Fail("no metadata", out error);
            if (!TryMap(sections, metadataRva, metadataSize, length, out long root)) return Fail("truncated", out error);
            long rootEnd = root + metadataSize;

            if (ReadU32(fs, br, root) != MetadataSignature) return Fail("no metadata", out error);
            uint versionLength = ReadU32(fs, br, root + 12);
            if (versionLength > 255) return Fail("bad metadata header", out error);
            long cursor = root + 16 + ((versionLength + 3) & ~3u);
            if (cursor + 4 > rootEnd) return Fail("truncated", out error);
            int streamCount = ReadU16(fs, br, cursor + 2);
            cursor += 4;
            if (streamCount == 0 || streamCount > MaxStreams) return Fail("bad metadata header", out error);

            long tablesAt = -1, tablesSize = 0, guidAt = -1, guidSize = 0;
            for (int i = 0; i < streamCount; i++)
            {
                if (cursor + 8 > rootEnd) return Fail("truncated", out error);
                uint offset = ReadU32(fs, br, cursor);
                uint size = ReadU32(fs, br, cursor + 4);
                cursor += 8;
                string name = ReadStreamName(fs, br, ref cursor, rootEnd);
                if (name == null) return Fail("bad metadata header", out error);
                if ((long)offset + size > metadataSize) return Fail("truncated", out error);

                if (name == "#~" || name == "#-")
                {
                    tablesAt = root + offset;
                    tablesSize = size;
                }
                else if (name == "#GUID")
                {
                    guidAt = root + offset;
                    guidSize = size;
                }
            }
            if (tablesAt < 0) return Fail("no metadata tables", out error);
            if (guidAt < 0) return Fail("no #GUID heap", out error);

            // Table stream header: HeapSizes at +6, Valid at +8, Sorted at +16, row counts at +24.
            if (tablesSize < 24) return Fail("truncated", out error);
            byte heapSizes = ReadU8(fs, br, tablesAt + 6);
            ulong valid = ReadU64(fs, br, tablesAt + 8);
            if ((valid & 1) == 0) return Fail("no Module table", out error);
            int presentTables = PopCount(valid);
            long rows = tablesAt + 24 + presentTables * 4L;
            // 0x40: 4 bytes of "extra data" after the row counts (System.Reflection.Metadata's
            // HeapSizes.ExtraData), written by some tools and obfuscators.
            if ((heapSizes & 0x40) != 0) rows += 4;

            uint moduleRows = ReadU32(fs, br, tablesAt + 24);   // Module is table 0, so its count comes first
            if (moduleRows == 0) return Fail("no Module row", out error);

            int stringIndexSize = (heapSizes & 0x01) != 0 ? 4 : 2;
            int guidIndexSize = (heapSizes & 0x02) != 0 ? 4 : 2;
            long mvidField = rows + 2 + stringIndexSize;   // Generation (u16), Name (#Strings index), Mvid
            if (mvidField + guidIndexSize > tablesAt + tablesSize) return Fail("truncated", out error);
            uint guidIndex = guidIndexSize == 4 ? ReadU32(fs, br, mvidField) : ReadU16(fs, br, mvidField);
            if (guidIndex == 0) return Fail("module has no MVID", out error);

            // The #GUID heap index is 1-based, 16 bytes per entry.
            long guidOffset = (guidIndex - 1L) * 16;
            if (guidOffset + 16 > guidSize || guidAt + guidOffset + 16 > length) return Fail("truncated", out error);
            fs.Position = guidAt + guidOffset;
            byte[] bytes = br.ReadBytes(16);
            if (bytes.Length != 16) return Fail("truncated", out error);
            mvid = new Guid(bytes);
            error = null;
            return true;
        }

        struct Section
        {
            public uint VirtualSize, VirtualAddress, RawSize, RawPointer;
        }

        static bool TryMap(Section[] sections, uint rva, uint size, long fileLength, out long offset)
        {
            foreach (var s in sections)
            {
                uint extent = Math.Max(s.VirtualSize, s.RawSize);
                if (rva < s.VirtualAddress || rva >= (long)s.VirtualAddress + extent) continue;
                long delta = rva - (long)s.VirtualAddress;
                if (delta + size > s.RawSize) break;   // not backed by file data
                offset = s.RawPointer + delta;
                if (offset + size > fileLength) break;
                return true;
            }
            offset = -1;
            return false;
        }

        static string ReadStreamName(FileStream fs, BinaryReader br, ref long cursor, long end)
        {
            // Null-terminated ASCII, padded to a 4-byte boundary, at most 32 bytes.
            var chars = new char[32];
            int n = 0;
            long start = cursor;
            while (true)
            {
                if (cursor >= end || n >= 32) return null;
                byte b = ReadU8(fs, br, cursor++);
                if (b == 0) break;
                chars[n++] = (char)b;
            }
            long used = cursor - start;
            cursor = start + ((used + 3) & ~3L);
            return new string(chars, 0, n);
        }

        static int PopCount(ulong value)
        {
            int count = 0;
            while (value != 0)
            {
                value &= value - 1;
                count++;
            }
            return count;
        }

        static byte ReadU8(FileStream fs, BinaryReader br, long at)
        {
            fs.Position = at;
            return br.ReadByte();
        }

        static ushort ReadU16(FileStream fs, BinaryReader br, long at)
        {
            fs.Position = at;
            return br.ReadUInt16();
        }

        static uint ReadU32(FileStream fs, BinaryReader br, long at)
        {
            fs.Position = at;
            return br.ReadUInt32();
        }

        static ulong ReadU64(FileStream fs, BinaryReader br, long at)
        {
            fs.Position = at;
            return br.ReadUInt64();
        }

        static bool Fail(string message, out string error)
        {
            error = message;
            return false;
        }
    }
}
