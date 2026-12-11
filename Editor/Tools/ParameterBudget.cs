using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// 同期パラメーターの bit 予算 (#41)。CheckParameterBudget / ValidateAvatar / OptimizeParameterBudget が
    /// 同じ数え方をするための共通の計算。Unity に依存しないので、回帰テストのハーネスが直接リンクする。
    ///
    /// 数え方は VRChat SDK の VRCExpressionParameters.Parameter.GetBitWidthByType と CalcTotalCost
    /// (アップロード時の判定) に合わせる: Bool は 1 bit、Int / Float は Bit Width (SDK 3.10.6 以降、
    /// 2〜8 に丸める。Bit Width の無い SDK では 8)、それ以外の型は 8。同期しないパラメーターは 0。
    /// </summary>
    internal static class ParameterBudget
    {
        public const int MaxBits = 256;
        public const int MinBitWidth = 2;
        public const int MaxBitWidth = 8;
        public const int DefaultBitWidth = 8;

        // VRCExpressionParameters.ValueType
        public const int TypeInt = 0;
        public const int TypeFloat = 1;
        public const int TypeBool = 2;

        public static bool IsNumeric(int valueType) => valueType == TypeInt || valueType == TypeFloat;

        /// <summary>Bit Width as the SDK applies it: clamped to 2..8, 8 when the SDK has no Bit Width.</summary>
        public static int EffectiveWidth(int? bitWidth) =>
            bitWidth.HasValue ? Math.Min(Math.Max(bitWidth.Value, MinBitWidth), MaxBitWidth) : DefaultBitWidth;

        /// <summary>
        /// Bits one synced parameter costs. Mirrors the SDK's GetBitWidthByType, including a raw
        /// width of 0 being clamped to 2.
        /// </summary>
        public static int BitCost(int valueType, int? bitWidth)
        {
            if (valueType == TypeBool) return 1;
            if (IsNumeric(valueType)) return EffectiveWidth(bitWidth);
            return DefaultBitWidth;
        }

        /// <summary>The width shown next to a parameter: Int/Float only, null for Bool and unknown types.</summary>
        public static int? DisplayWidth(int valueType, int? bitWidth) =>
            IsNumeric(valueType) ? EffectiveWidth(bitWidth) : (int?)null;

        public static string TypeName(int valueType)
        {
            switch (valueType)
            {
                case TypeInt: return "Int";
                case TypeFloat: return "Float";
                case TypeBool: return "Bool";
                default: return $"Unknown({valueType})";
            }
        }

        /// <summary>VRCExpressionParameters.ValueType for an Animator parameter type name, or -1.</summary>
        public static int ValueTypeFromName(string typeName)
        {
            switch (typeName)
            {
                case "Int": return TypeInt;
                case "Float": return TypeFloat;
                case "Bool": return TypeBool;
                default: return -1;
            }
        }

        public sealed class Entry
        {
            public string Name;
            public string Type;
            /// <summary>Effective Bit Width for Int/Float; null for Bool and unknown types.</summary>
            public int? Width;
            public int Bits;
            public bool Synced;
            /// <summary>null when the source has no "saved" flag (NDMF additions).</summary>
            public bool? Saved;
            public string Origin;
        }

        public static Entry Make(string name, int valueType, int? bitWidth, bool synced, bool? saved, string origin) =>
            new Entry
            {
                Name = name,
                Type = TypeName(valueType),
                Width = DisplayWidth(valueType, bitWidth),
                Bits = BitCost(valueType, bitWidth),
                Synced = synced,
                Saved = saved,
                Origin = origin,
            };

        public static int TotalSyncedBits(IEnumerable<Entry> entries)
        {
            int total = 0;
            if (entries == null) return 0;
            foreach (var e in entries)
                if (e != null && e.Synced) total += e.Bits;
            return total;
        }

        /// <summary>
        /// Adds <paramref name="extra"/> to a copy of <paramref name="primary"/>, one entry per name
        /// (ordinal). A primary entry always wins; an extra entry whose name is already present is
        /// dropped, and when its type or bits differ a line is added to <paramref name="conflicts"/>.
        /// Extras that repeat each other are deduped the same way (first one wins).
        /// </summary>
        public static List<Entry> MergeByName(List<Entry> primary, IEnumerable<Entry> extra, List<string> conflicts)
        {
            var result = new List<Entry>();
            var byName = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (primary != null)
            {
                foreach (var e in primary)
                {
                    if (e == null || e.Name == null || byName.ContainsKey(e.Name)) continue;
                    byName[e.Name] = e;
                    result.Add(e);
                }
            }
            if (extra != null)
            {
                foreach (var e in extra)
                {
                    if (e == null || e.Name == null) continue;
                    if (byName.TryGetValue(e.Name, out var kept))
                    {
                        if (conflicts != null && (kept.Type != e.Type || kept.Bits != e.Bits))
                            conflicts.Add($"{e.Name}: {kept.Origin} {kept.Type} {kept.Bits}bit vs {e.Origin} {e.Type} {e.Bits}bit — counted once");
                        continue;
                    }
                    byName[e.Name] = e;
                    result.Add(e);
                }
            }
            return result;
        }

        private static Entry Copy(Entry e) =>
            new Entry
            {
                Name = e.Name,
                Type = e.Type,
                Width = e.Width,
                Bits = e.Bits,
                Synced = e.Synced,
                Saved = e.Saved,
                Origin = e.Origin,
            };

        /// <summary>
        /// Applies NDMF's build-time view of the asset's own parameters. NDMF merges a same-name
        /// parameter declared elsewhere (e.g. Modular Avatar Parameters) into the avatar descriptor's
        /// entry: it ORs WantSynced and resolves the type, and the merged entry keeps the descriptor
        /// as its source. <paramref name="buildView"/> holds those descriptor entries as NDMF reports
        /// them (Synced = WantSynced; Type null when NDMF left it undecided).
        /// An asset entry that is local but built synced is counted synced; an entry whose type NDMF
        /// resolved differently takes NDMF's type and bits. When only the sync flag changes, the
        /// asset's own bits are kept (its Bit Width is exact; NDMF may not know Bit Width).
        /// Each change adds a line to <paramref name="conflicts"/>. Returns a new list; the asset
        /// entries are not modified.
        /// </summary>
        public static List<Entry> ApplyBuildView(List<Entry> asset, IEnumerable<Entry> buildView, List<string> conflicts)
        {
            var result = new List<Entry>();
            if (asset == null) return result;

            var view = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (buildView != null)
            {
                foreach (var v in buildView)
                    if (v != null && v.Name != null && !view.ContainsKey(v.Name)) view[v.Name] = v;
            }

            foreach (var a in asset)
            {
                if (a == null) continue;
                if (a.Name == null || !view.TryGetValue(a.Name, out var v))
                {
                    result.Add(a);
                    continue;
                }

                bool typeChanged = v.Type != null && v.Type != a.Type;
                bool madeSynced = v.Synced && !a.Synced;
                if (!typeChanged && !madeSynced)
                {
                    result.Add(a);
                    continue;
                }

                var c = Copy(a);
                if (typeChanged)
                {
                    c.Type = v.Type;
                    c.Width = v.Width;
                    c.Bits = v.Bits;
                }
                if (madeSynced) c.Synced = true;
                c.Origin = madeSynced ? $"{a.Origin}, made synced at build" : $"{a.Origin}, type {v.Type} at build";

                if (conflicts != null)
                {
                    conflicts.Add(madeSynced
                        ? $"{a.Name}: local in {a.Origin} but synced at build ({c.Type} {c.Bits}bit) — counted synced"
                        : $"{a.Name}: {a.Origin} {a.Type} {a.Bits}bit vs build {c.Type} {c.Bits}bit — counted as built");
                }
                result.Add(c);
            }
            return result;
        }

        /// <summary>
        /// Origins of baked parameters: "asset" for a name the asset has ("asset, made synced at build"
        /// when the asset has it local and the bake synced it), the origin of the matching NDMF
        /// addition (the component that adds it), or "added at build" when neither knows the name.
        /// </summary>
        public static void AssignBakedOrigins(List<Entry> baked, List<Entry> asset, IEnumerable<Entry> additions)
        {
            if (baked == null) return;

            var assetByName = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (asset != null)
            {
                foreach (var a in asset)
                    if (a != null && a.Name != null && !assetByName.ContainsKey(a.Name)) assetByName[a.Name] = a;
            }
            var addedBy = new Dictionary<string, string>(StringComparer.Ordinal);
            if (additions != null)
            {
                foreach (var x in additions)
                    if (x != null && x.Name != null && !addedBy.ContainsKey(x.Name)) addedBy[x.Name] = x.Origin;
            }

            foreach (var e in baked)
            {
                if (e == null) continue;
                if (e.Name != null && assetByName.TryGetValue(e.Name, out var a))
                    e.Origin = e.Synced && !a.Synced ? "asset, made synced at build" : "asset";
                else if (e.Name != null && addedBy.TryGetValue(e.Name, out var origin) && !string.IsNullOrEmpty(origin))
                    e.Origin = origin;
                else
                    e.Origin = "added at build";
            }
        }

        /// <summary>"name (Int, width 4) = 4bit [Saved] ← origin" / "name (Bool) = 1bit ← origin".</summary>
        public static string FormatEntry(Entry e)
        {
            var sb = new StringBuilder();
            sb.Append(e.Name).Append(" (").Append(e.Type);
            if (e.Width.HasValue) sb.Append(", width ").Append(e.Width.Value.ToString(CultureInfo.InvariantCulture));
            sb.Append(") = ").Append(e.Bits.ToString(CultureInfo.InvariantCulture)).Append("bit");
            if (e.Saved == true) sb.Append(" [Saved]");
            if (!string.IsNullOrEmpty(e.Origin)) sb.Append(" ← ").Append(e.Origin);
            return sb.ToString();
        }

        public static float UsagePercent(int total) => total / (float)MaxBits * 100f;

        /// <summary>"  Usage: [====----] 180/256 bits (70.3%)"</summary>
        public static string FormatUsage(int total)
        {
            float usage = UsagePercent(total);
            int filled = (int)(usage / 5);
            string bar = new string('=', Math.Max(Math.Min(filled, 20), 0)) + new string('-', Math.Max(20 - filled, 0));
            return $"  Usage: [{bar}] {total}/{MaxBits} bits ({usage.ToString("F1", CultureInfo.InvariantCulture)}%)";
        }

        public static string FormatStatus(int total)
        {
            if (total > MaxBits) return "  [Error] OVER BUDGET! Reduce synced parameters.";
            if (UsagePercent(total) > 90) return "  [Warning] Nearly full. Consider using local parameters where possible.";
            return "  [OK] Within budget.";
        }

        public static string FormatRemaining(int total)
        {
            int remaining = Math.Max(MaxBits - total, 0);
            return $"  Remaining: {remaining} bits ({remaining / 8} Int/Float at 8bit or {remaining} Bool parameters).";
        }

        /// <summary>
        /// "asset 180 / ndmf 241 (+61 bits added at build time)". The suffix compares the last value
        /// with the first and is left out when they are equal.
        /// </summary>
        public static string FormatComparison(params (string label, int bits)[] parts)
        {
            if (parts == null || parts.Length == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) sb.Append(" / ");
                sb.Append(parts[i].label).Append(' ').Append(parts[i].bits.ToString(CultureInfo.InvariantCulture));
            }
            int diff = parts[parts.Length - 1].bits - parts[0].bits;
            if (diff > 0) sb.Append($" (+{diff} bits added at build time)");
            else if (diff < 0) sb.Append($" ({diff} bits: removed at build time)");
            return sb.ToString();
        }

        public static bool AllEqual(params (string label, int bits)[] parts)
        {
            if (parts == null) return true;
            for (int i = 1; i < parts.Length; i++)
                if (parts[i].bits != parts[0].bits) return false;
            return true;
        }
    }
}
