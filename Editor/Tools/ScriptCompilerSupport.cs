using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// No UnityEngine / UnityEditor here: the Tests~/ScriptCompiler harness links this file directly.

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// Everything RunEditorScript / RunEditorScriptAsync need to compile a script that does not touch
    /// Unity: the source wrapper, the C# 9.0 compile through the Roslyn compiler bundled with the
    /// editor (dotnet exec csc.dll with a response file), and the compile-error formatting shared by
    /// that compiler and the legacy Mono (CodeDom) fallback.
    ///
    /// Why a response file: every option, reference and source path goes into compile.rsp, and the
    /// command line only carries "@compile.rsp". Its length no longer grows with the reference count,
    /// so the 32767-char Windows command-line limit that forced the CodeDom path onto a whitelist does
    /// not apply here.
    /// </summary>
    internal static class ScriptCompilerSupport
    {
        /// <summary>Same level Unity 2022.3 passes to the same compiler for normal project scripts.</summary>
        internal const string LanguageVersion = "9.0";

        /// <summary>One compiler message, from either compiler, in the form the formatter consumes.</summary>
        internal sealed class ScriptDiagnostic
        {
            public string Id;
            public string Message;
            public int Line;
            public int Column;
            public bool IsWarning;
            public bool HasLocation => Line > 0;
        }

        // ── locating the bundled compiler ────────────────────────────────────

        /// <summary>
        /// Finds the bundled .NET host and Roslyn under the editor's contents folder
        /// (EditorApplication.applicationContentsPath: Editor/Data on Windows, Unity.app/Contents on
        /// macOS — both hold NetCoreRuntime/ and DotNetSdkRoslyn/).
        /// </summary>
        internal static bool TryLocateRoslyn(string editorContentsPath, bool isWindows, out string dotnetPath,
                                             out string cscPath, out string reason)
        {
            dotnetPath = null;
            cscPath = null;
            reason = null;
            if (string.IsNullOrEmpty(editorContentsPath))
            {
                reason = "the editor contents path is unknown";
                return false;
            }

            string dotnet = Path.Combine(editorContentsPath, "NetCoreRuntime", isWindows ? "dotnet.exe" : "dotnet");
            string csc = Path.Combine(editorContentsPath, "DotNetSdkRoslyn", "csc.dll");
            var missing = new List<string>();
            if (!File.Exists(dotnet)) missing.Add(dotnet);
            if (!File.Exists(csc)) missing.Add(csc);
            if (missing.Count > 0)
            {
                reason = "not found: " + string.Join(", ", missing);
                return false;
            }

            dotnetPath = dotnet;
            cscPath = csc;
            return true;
        }

        // ── source wrapper ───────────────────────────────────────────────────

        /// <summary>
        /// Counts line breaks the way Roslyn does when it numbers lines: "\r\n" is one break, and a
        /// lone '\r', '\n', U+0085, U+2028 or U+2029 is one each. lineOffset/membersOffset are built
        /// from this, so a compiler line number minus the offset lands on the caller's own line.
        /// </summary>
        internal static int CountLineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int count = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    count++;
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                }
                else if (c == '\n' || c == '\u0085' || c == '\u2028' || c == '\u2029')
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Wraps the submitted body in the shell that makes it compilable, and reports how many lines that
        /// shell put in front of it so compile errors can be renumbered into the caller's own line numbers.
        ///
        /// The count is MEASURED, not hardcoded. A constant here shifts every reported error line by one
        /// the first time somebody adds a using to the preamble, and a line number that is quietly off by
        /// one is far harder to notice than one that is obviously wrong.
        /// </summary>
        internal static string BuildSource(string code, List<string> extraUsings, string members,
                                           out int lineOffset, out int membersOffset)
        {
            var preamble = new List<string>
            {
                "using System;",
                "using System.Linq;",
                "using System.Collections.Generic;",
                "using System.Text;",
                "using UnityEngine;",
                "using UnityEditor;",
                // System.Object and UnityEngine.Object both exist, so the most common line in any editor
                // script — Object.FindObjectsOfType<T>() — does not compile once both namespaces are open.
                // A plain Unity project never hits this because it has no 'using System;' at the top; only
                // scripts submitted here do. The alias does not shadow the 'object' keyword, and code that
                // already writes UnityEngine.Object in full keeps working.
                "using Object = UnityEngine.Object;",
            };
            if (extraUsings != null)
                preamble.AddRange(extraUsings.Select(ns => $"using {ns.TrimEnd(';')};"));
            preamble.Add("namespace AgentScript {");
            preamble.Add("  public static class DynamicScript {");
            preamble.Add("    public static object Execute() {");

            var sb = new StringBuilder();
            lineOffset = 0;
            foreach (string line in preamble)
            {
                sb.AppendLine(line);
                // Counted per emitted LINE, not per entry: SplitList only breaks on ';' and ',', so a
                // usings value containing a newline arrives as one entry and writes two source lines.
                // Counting entries would put the off-by-N straight back.
                lineOffset += 1 + CountLineBreaks(line);
            }

            sb.AppendLine(code);
            int emitted = lineOffset + 1 + CountLineBreaks(code);

            // Always end Execute with a default return. Testing `code` for "return " is not enough: a
            // return inside a local function or lambda does not return from Execute, so a value-returning
            // helper with no outer return (`int F() { return 1; }\nF();`) would fail with CS0161. When
            // `code` already ends in a return, this line is unreachable, which both compilers report as
            // warning CS0162 only, and warnings are never shown.
            sb.AppendLine("      return null;");
            emitted++;

            sb.AppendLine("    }");   // end Execute
            emitted++;

            // members goes at CLASS scope, after Execute: helpers shared across calls, iterators and
            // nested types. With C# 9.0 a helper can also be a local function inside `code`, but the
            // legacy Mono fallback compiler rejects local functions, and there members is the only place
            // a method can go. Placing it after Execute also keeps every line number in `code` exactly
            // where the caller wrote it.
            if (string.IsNullOrWhiteSpace(members))
            {
                membersOffset = -1;
            }
            else
            {
                membersOffset = emitted;
                sb.AppendLine(members);
            }

            sb.AppendLine("  }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        // ── response file / command line ─────────────────────────────────────

        /// <summary>
        /// Quotes a path for a csc response file. Forward slashes (what Unity's own rsp uses) avoid
        /// Roslyn's rule that backslashes before a quote are escapes; an embedded '"' (only possible on
        /// Unix) is escaped as \".
        /// </summary>
        internal static string QuoteRspPath(string path, bool normalizeSlashes)
        {
            string p = path ?? "";
            if (normalizeSlashes) p = p.Replace('\\', '/');
            return "\"" + p.Replace("\"", "\\\"") + "\"";
        }

        internal static string BuildResponseFile(string outputPath, string sourcePath, IEnumerable<string> referencePaths,
                                                 bool normalizeSlashes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("-target:library");
            sb.AppendLine("-out:" + QuoteRspPath(outputPath, normalizeSlashes));
            sb.AppendLine("-langversion:" + LanguageVersion);
            sb.AppendLine("-nologo");
            sb.AppendLine("-utf8output");
            sb.AppendLine("-preferreduilang:en-US");
            sb.AppendLine("-codepage:65001");
            sb.AppendLine("-debug-");
            sb.AppendLine("-optimize-");
            sb.AppendLine("-nowarn:1701,1702");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (referencePaths != null)
            {
                foreach (string reference in referencePaths)
                {
                    if (string.IsNullOrEmpty(reference)) continue;
                    string key;
                    try { key = Path.GetFullPath(reference); }
                    catch { key = reference; }
                    if (!seen.Add(key)) continue;
                    sb.AppendLine("-r:" + QuoteRspPath(reference, normalizeSlashes));
                }
            }

            sb.AppendLine(QuoteRspPath(sourcePath, normalizeSlashes));
            return sb.ToString();
        }

        /// <summary>
        /// Arguments for the bundled dotnet host. /noconfig is not allowed inside a response file
        /// (CS2023), so it stays here. No /shared: a cold compile takes under a second, and this way no
        /// VBCSCompiler server is spawned or depended on.
        /// </summary>
        internal static string BuildArguments(string cscPath, string rspPath)
        {
            return $"exec \"{cscPath}\" /nostdlib /noconfig \"@{rspPath}\"";
        }

        // ── diagnostics ──────────────────────────────────────────────────────

        // Lazy file part so a path containing '(' still parses: the position group is what anchors it.
        private static readonly Regex s_located = new Regex(
            @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\)\s*:\s*(?<sev>error|warning|info)\s+(?<id>[A-Za-z]+\d+)\s*:\s*(?<msg>.*)$",
            RegexOptions.CultureInvariant);

        // "error CS0006: ..." and "CSC : error CS2001: ..."
        private static readonly Regex s_unlocated = new Regex(
            @"^(?:[^:]*?\s*:\s*)?(?<sev>error|warning)\s+(?<id>[A-Za-z]+\d+)\s*:\s*(?<msg>.*)$",
            RegexOptions.CultureInvariant);

        internal static List<ScriptDiagnostic> ParseDiagnostics(string output)
        {
            var list = new List<ScriptDiagnostic>();
            if (string.IsNullOrEmpty(output)) return list;

            foreach (string raw in Regex.Split(output, "\r?\n"))
            {
                string line = raw.TrimEnd('\r').Trim();
                if (line.Length == 0) continue;

                var m = s_located.Match(line);
                if (m.Success)
                {
                    int.TryParse(m.Groups["line"].Value, out int ln);
                    int.TryParse(m.Groups["col"].Value, out int col);
                    list.Add(new ScriptDiagnostic
                    {
                        Id = m.Groups["id"].Value,
                        Message = m.Groups["msg"].Value.Trim(),
                        Line = ln,
                        Column = col,
                        IsWarning = m.Groups["sev"].Value != "error",
                    });
                    continue;
                }

                m = s_unlocated.Match(line);
                if (m.Success)
                {
                    list.Add(new ScriptDiagnostic
                    {
                        Id = m.Groups["id"].Value,
                        Message = m.Groups["msg"].Value.Trim(),
                        IsWarning = m.Groups["sev"].Value != "error",
                    });
                }
                // Anything else (banner, blank, "compilation failed" summaries) is ignored.
            }
            return list;
        }

        /// <summary>
        /// Errors that say the REFERENCE SET is wrong for this compiler rather than that the script is:
        /// a type defined twice, a missing core type, a version or identity clash, an unreadable file.
        /// The legacy compiler tolerated some of these sets, so a call that hits one is compiled there
        /// instead of reporting an error the caller cannot fix.
        /// </summary>
        private static readonly HashSet<string> s_environmentErrorIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CS0006", "CS0009", "CS0430", "CS0433", "CS0518", "CS1703", "CS1704", "CS1705", "CS2011",
        };

        internal static bool IsEnvironmentError(string id) => id != null && s_environmentErrorIds.Contains(id);

        /// <summary>
        /// Formats compile errors from either compiler. lineOffset / membersOffset come from BuildSource;
        /// both compilers report 1-based lines of the single generated source file.
        /// </summary>
        internal static string FormatCompileErrors(IEnumerable<ScriptDiagnostic> diags, int lineOffset, int membersOffset,
                                                   IReadOnlyCollection<string> referencedNames, string compilerNote)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Compile Error:");
            bool sawMissingType = false;
            foreach (var err in diags ?? Enumerable.Empty<ScriptDiagnostic>())
            {
                if (err == null || err.IsWarning) continue;
                int line = err.Line - lineOffset;
                if (!err.HasLocation)
                    // No position at all (a missing reference file, a compiler option): it belongs to
                    // neither the caller's code nor the preamble, so it is shown as it came.
                    sb.AppendLine($"  {err.Id}: {err.Message}");
                // members sits after everything else, so its lines are the largest — test it first.
                else if (membersOffset >= 0 && err.Line > membersOffset)
                    sb.AppendLine($"  members line {err.Line - membersOffset}: {err.Message}");
                else if (line > 0)
                    sb.AppendLine($"  Line {line}: {err.Message}");
                else if (err.Id == "CS0161")
                    // "not all code paths return a value" on the generated Execute(). BuildSource always
                    // appends `return null;`, so this only happens when `code` leaves a brace unbalanced
                    // and the automatic return lands outside Execute; kept as a safety net.
                    sb.AppendLine($"  (in the generated preamble, not in your code): {err.Message} " +
                                  "— Execute() must return a value: check that the braces in `code` are balanced " +
                                  "and end it with a `return ...;` (e.g. `return null;`). A 'return' inside a local " +
                                  "function or lambda does not return from Execute().");
                else
                    // The error sits in the generated wrapper, which the caller never wrote. A zero or
                    // negative line number sends them hunting for a line that does not exist; the only
                    // thing they can act on is the argument that produced it.
                    sb.AppendLine($"  (in the generated preamble, not in your code): {err.Message} " +
                                  "— check `usings`: entries are ';' separated and each must be a bare " +
                                  "namespace, with no newlines.");
                // CS0246 (type not found) / CS0234 (namespace member missing) / CS0012 (type defined in
                // an assembly that is not referenced) almost always mean a missing reference, not a typo
                // in the user's code.
                if (err.Id == "CS0246" || err.Id == "CS0234" || err.Id == "CS0012")
                    sawMissingType = true;
            }

            if (sawMissingType)
            {
                sb.AppendLine();
                sb.AppendLine("A type could not be resolved. Referenced assemblies were:");
                sb.AppendLine("  " + string.Join(", ", (referencedNames ?? Array.Empty<string>())
                                                        .OrderBy(r => r, StringComparer.Ordinal)));
                sb.AppendLine("Pass the missing one via additionalReferences (e.g. 'System.Core'), " +
                              "and any missing namespace via usings.");
            }

            if (!string.IsNullOrEmpty(compilerNote))
            {
                sb.AppendLine();
                sb.AppendLine(compilerNote);
            }
            return sb.ToString().TrimEnd();
        }

        // ── running the compiler ─────────────────────────────────────────────

        internal enum RoslynStatus
        {
            /// <summary>Compiled; AssemblyBytes holds the dll.</summary>
            Succeeded,
            /// <summary>The script has errors at a source location; report them.</summary>
            CompileErrors,
            /// <summary>The reference set was rejected (see IsEnvironmentError); try the fallback for this call.</summary>
            ReferenceErrors,
            /// <summary>The compiler could not run or failed without a located error; use the fallback.</summary>
            Unavailable,
        }

        internal sealed class RoslynResult
        {
            public RoslynStatus Status;
            public List<ScriptDiagnostic> Diagnostics = new List<ScriptDiagnostic>();
            public byte[] AssemblyBytes;
            public string FailureReason;
            public string RawOutput;
        }

        /// <summary>
        /// The compile runs on the editor's main thread, and MCP clients give up on a call at about
        /// 60 s. A cold compile takes about a second, so 25 s is ample and still leaves time for the
        /// legacy compiler to finish the same call inside the client's window if this one hangs.
        /// </summary>
        internal const int DefaultCompileTimeoutMs = 25000;

        /// <summary>
        /// Identifies a reference set independent of order, duplicates and path spelling, so a set the
        /// C# 9.0 compiler has rejected once (RoslynStatus.ReferenceErrors) can go straight to the
        /// fallback compiler next time instead of paying for two compiles.
        /// </summary>
        internal static string ReferenceSetKey(IEnumerable<string> referencePaths)
        {
            var keys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (referencePaths != null)
            {
                foreach (string reference in referencePaths)
                {
                    if (string.IsNullOrEmpty(reference)) continue;
                    string key;
                    try { key = Path.GetFullPath(reference); }
                    catch { key = reference; }
                    keys.Add(key.Replace('\\', '/'));
                }
            }
            return string.Join("\n", keys);
        }

        /// <summary>
        /// Compiles one source file with the bundled Roslyn in a fresh temp folder and returns the dll
        /// bytes or the diagnostics. Never throws. The folder is deleted afterwards.
        /// workRoot is for tests; null means %TEMP%/UnityAgent/ScriptCompile.
        /// </summary>
        internal static RoslynResult CompileWithRoslyn(string dotnetPath, string cscPath, string source,
                                                       IEnumerable<string> referencePaths, bool normalizeSlashes,
                                                       int timeoutMs = DefaultCompileTimeoutMs, string workRoot = null)
        {
            var result = new RoslynResult();
            string guid = Guid.NewGuid().ToString("N");
            string workDir = null;
            try
            {
                workDir = Path.Combine(workRoot ?? Path.Combine(Path.GetTempPath(), "UnityAgent", "ScriptCompile"), guid);
                Directory.CreateDirectory(workDir);

                string sourcePath = Path.Combine(workDir, "Script.cs");
                string rspPath = Path.Combine(workDir, "compile.rsp");
                // A unique file name gives each compile a unique assembly identity, so loading one more
                // into the domain never collides with an earlier script.
                string outputPath = Path.Combine(workDir, "AgentScript_" + guid.Substring(0, 8) + ".dll");

                File.WriteAllText(sourcePath, source ?? "", new UTF8Encoding(true));
                File.WriteAllText(rspPath, BuildResponseFile(outputPath, sourcePath, referencePaths, normalizeSlashes),
                                  new UTF8Encoding(false));

                var psi = new ProcessStartInfo
                {
                    FileName = dotnetPath,
                    Arguments = BuildArguments(cscPath, rspPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = workDir,
                };

                Process process;
                try
                {
                    process = Process.Start(psi);
                }
                catch (Exception ex)
                {
                    result.Status = RoslynStatus.Unavailable;
                    result.FailureReason = $"could not start {dotnetPath}: {ex.Message}";
                    return result;
                }
                if (process == null)
                {
                    result.Status = RoslynStatus.Unavailable;
                    result.FailureReason = $"could not start {dotnetPath}";
                    return result;
                }

                using (process)
                {
                    // Both streams are drained concurrently before waiting, so a full pipe can never
                    // block the compiler.
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();

                    if (!process.WaitForExit(timeoutMs))
                    {
                        try { process.Kill(); } catch { }
                        try { process.WaitForExit(2000); } catch { }
                        result.Status = RoslynStatus.Unavailable;
                        result.FailureReason = $"the compiler timed out after {timeoutMs / 1000} s";
                        return result;
                    }

                    string output;
                    try
                    {
                        System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdout, stderr }, 5000);
                        output = (stdout.IsCompleted ? stdout.Result : "") + "\n" + (stderr.IsCompleted ? stderr.Result : "");
                    }
                    catch (Exception ex)
                    {
                        output = "(output unreadable: " + ex.Message + ")";
                    }
                    result.RawOutput = output;
                    result.Diagnostics = ParseDiagnostics(output);

                    int exitCode = process.ExitCode;
                    var errors = result.Diagnostics.Where(d => !d.IsWarning).ToList();

                    if (exitCode == 0 && File.Exists(outputPath))
                    {
                        result.Status = RoslynStatus.Succeeded;
                        result.AssemblyBytes = File.ReadAllBytes(outputPath);
                        return result;
                    }

                    var environment = errors.FirstOrDefault(d => IsEnvironmentError(d.Id));
                    if (environment != null)
                    {
                        result.Status = RoslynStatus.ReferenceErrors;
                        result.FailureReason = $"it rejected the reference set ({environment.Id}: {environment.Message})";
                        return result;
                    }

                    if (errors.Any(d => d.HasLocation))
                    {
                        result.Status = RoslynStatus.CompileErrors;
                        return result;
                    }

                    result.Status = RoslynStatus.Unavailable;
                    result.FailureReason = $"the compiler exited with code {exitCode}: " + FirstLines(output, 3);
                    return result;
                }
            }
            catch (Exception ex)
            {
                result.Status = RoslynStatus.Unavailable;
                result.FailureReason = "the compile could not be prepared: " + ex.Message;
                return result;
            }
            finally
            {
                if (workDir != null)
                {
                    try { Directory.Delete(workDir, true); } catch { }
                }
            }
        }

        private static string FirstLines(string text, int count)
        {
            var lines = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                    .Select(l => l.Trim())
                                    .Where(l => l.Length > 0)
                                    .Take(count)
                                    .ToList();
            return lines.Count == 0 ? "(no output)" : string.Join(" | ", lines);
        }
    }
}
