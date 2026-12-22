using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AjisaiFlow.UnityAgent.Editor.Tools;
using Diag = AjisaiFlow.UnityAgent.Editor.Tools.ScriptCompilerSupport.ScriptDiagnostic;

// RunEditorScript / RunEditorScriptAsync のコンパイル (#44)。
// エディター同梱の Roslyn に渡す rsp の組み立て、csc の出力の読み取り、行番号の補正を確かめる。
// 環境変数 UNITYAGENT_UNITY_DATA にエディターの Data フォルダーを渡すと、実際に csc.dll でコンパイルする。
internal static class Program
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        _checks++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}\n  expected: {expected}\n  actual:   {actual}");
    }

    private static int Main()
    {
        try
        {
            ParseDiagnostics();
            ResponseFile();
            Arguments();
            LocateRoslyn();
            LineBreaks();
            SourceAndErrors();
            string live = Live();
            Console.WriteLine($"ScriptCompiler: {_checks} checks passed.{live}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void ParseDiagnostics()
    {
        string output =
            "Microsoft (R) Visual C# Compiler version 4.3.1\r\n" +
            "Copyright (C) Microsoft Corporation. All rights reserved.\r\n" +
            "\r\n" +
            @"C:\Users\a b\Temp (1)\Script.cs(13,42): error CS0103: The name 'undefinedThing' does not exist in the current context" + "\r\n" +
            @"C:\x\Script.cs(4,9,4,12): warning CS0168: The variable 'e' is declared but never used" + "\r\n" +
            "/tmp/u/Script.cs(2,1): info CS8019: Unnecessary using directive.\n" +
            "error CS0006: Metadata file 'nonexist.dll' could not be found\n" +
            "CSC : error CS2001: Source file 'x.cs' could not be found.\n" +
            "   \n";
        var d = ScriptCompilerSupport.ParseDiagnostics(output);
        Equal(5, d.Count, "Banner and blank lines are ignored; five diagnostics remain.");

        Equal("CS0103", d[0].Id, "Located error id.");
        Equal(13, d[0].Line, "Located error line, with spaces and '(' in the path.");
        Equal(42, d[0].Column, "Located error column.");
        Check(!d[0].IsWarning && d[0].HasLocation, "Located error is an error with a location.");
        Equal("The name 'undefinedThing' does not exist in the current context", d[0].Message, "Message, CR stripped.");

        Equal("CS0168", d[1].Id, "Warning with a span position.");
        Equal(4, d[1].Line, "Span position keeps the start line.");
        Check(d[1].IsWarning, "Warning line yields IsWarning.");

        Check(d[2].IsWarning && d[2].Id == "CS8019", "info maps to IsWarning.");

        Equal("CS0006", d[3].Id, "Unlocated error id.");
        Check(!d[3].HasLocation && !d[3].IsWarning, "error CS0006 is an unlocated error.");
        Equal("Metadata file 'nonexist.dll' could not be found", d[3].Message, "Unlocated message.");

        Equal("CS2001", d[4].Id, "'CSC : error' prefix parses.");
        Check(!d[4].HasLocation, "CSC-prefixed error has no location.");

        Equal(0, ScriptCompilerSupport.ParseDiagnostics("").Count, "Empty output.");
        Equal(0, ScriptCompilerSupport.ParseDiagnostics(null).Count, "Null output.");

        Check(ScriptCompilerSupport.IsEnvironmentError("CS0433"), "CS0433 is a reference-set error.");
        Check(!ScriptCompilerSupport.IsEnvironmentError("CS0103"), "CS0103 is a script error.");
        Check(!ScriptCompilerSupport.IsEnvironmentError("CS0012"), "CS0012 is reported to the caller, not a fallback.");
    }

    private static void ResponseFile()
    {
        var refs = new List<string>
        {
            @"C:\Program Files\Unity\Data\Managed\UnityEngine\UnityEngine.CoreModule.dll",
            @"C:\Program Files\Unity\Data\Managed\UnityEngine\UnityEngine.CoreModule.dll",
            @"c:\program files\unity\data\managed\unityengine\unityengine.coremodule.dll",
            @"C:\Program Files\Unity\Data\MonoBleedingEdge\lib\mono\unityjit-win32\mscorlib.dll",
        };
        string rsp = ScriptCompilerSupport.BuildResponseFile(@"C:\t\out.dll", @"C:\t\Script.cs", refs, true);
        var lines = rsp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        Check(lines.Contains("-langversion:9.0"), "rsp sets -langversion:9.0.");
        Check(lines.Contains("-target:library"), "rsp sets -target:library.");
        Check(lines.Contains("-nologo"), "rsp sets -nologo.");
        Check(lines.Contains("-preferreduilang:en-US"), "rsp asks for English diagnostics.");
        Check(lines.Contains("-utf8output"), "rsp asks for UTF-8 output.");
        Check(!rsp.Contains("noconfig"), "/noconfig must not be in the rsp (CS2023).");
        Check(!rsp.Contains("\\"), "Backslashes are normalized when requested.");
        Equal("-out:\"C:/t/out.dll\"", lines.First(l => l.StartsWith("-out:")), "Output path quoted.");
        Equal(1, lines.Count(l => l.StartsWith("-r:") && l.IndexOf("UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase) >= 0),
              "Each reference appears once (case-insensitive).");
        Check(lines.Contains("-r:\"C:/Program Files/Unity/Data/MonoBleedingEdge/lib/mono/unityjit-win32/mscorlib.dll\""),
              "References are quoted.");
        Equal("\"C:/t/Script.cs\"", lines.Last(), "Source path is quoted and last.");

        string keep = ScriptCompilerSupport.BuildResponseFile(@"C:\t\out.dll", @"C:\t\Script.cs", refs, false);
        Check(keep.Contains(@"-out:""C:\t\out.dll"""), "Backslashes kept when not normalizing.");

        Equal("\"/tmp/a\\\"b.dll\"", ScriptCompilerSupport.QuoteRspPath("/tmp/a\"b.dll", false), "Embedded quote is escaped.");

        // 600 references of ~120 chars: the rsp is far beyond 32767 chars, the command line is not.
        var many = Enumerable.Range(0, 600)
                             .Select(i => @"C:\Users\someone\Projects\SomeUnityProject\Library\PackageCache\com.vendor.package@1.2.3\Runtime\Plugins\Assembly" + i.ToString("D4") + ".dll")
                             .ToList();
        Check(many.All(p => p.Length >= 110), "Fixture paths are long.");
        string big = ScriptCompilerSupport.BuildResponseFile(@"C:\t\out.dll", @"C:\t\Script.cs", many, true);
        Check(big.Length > 32767, "Fixture rsp exceeds the command-line limit.");
        Equal(600, big.Split('\n').Count(l => l.StartsWith("-r:")), "All 600 references are in the rsp.");
        string args = ScriptCompilerSupport.BuildArguments(@"C:\Unity\Data\DotNetSdkRoslyn\csc.dll", @"C:\t\compile.rsp");
        Check(args.Length < 1000 && args.Contains("@"), "The command line only names the rsp.");
    }

    private static void Arguments()
    {
        string args = ScriptCompilerSupport.BuildArguments("/u/csc.dll", "/t/compile.rsp");
        Check(args.StartsWith("exec \""), "Arguments start with exec \"<csc>\".");
        Check(args.Contains("/nostdlib") && args.Contains("/noconfig"), "Arguments carry /nostdlib /noconfig.");
        Check(args.EndsWith("\"@/t/compile.rsp\""), "The rsp argument is quoted.");
        Check(!args.Contains("/shared"), "No compiler server.");
    }

    private static void LocateRoslyn()
    {
        string root = Path.Combine(Path.GetTempPath(), "UnityAgentScriptCompilerTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "NetCoreRuntime"));
            Directory.CreateDirectory(Path.Combine(root, "DotNetSdkRoslyn"));
            File.WriteAllText(Path.Combine(root, "NetCoreRuntime", "dotnet.exe"), "");
            File.WriteAllText(Path.Combine(root, "NetCoreRuntime", "dotnet"), "");

            Check(!ScriptCompilerSupport.TryLocateRoslyn(root, true, out _, out _, out string reason),
                  "Missing csc.dll is not found.");
            Check(reason.Contains("csc.dll"), "Reason names csc.dll: " + reason);

            File.WriteAllText(Path.Combine(root, "DotNetSdkRoslyn", "csc.dll"), "");
            Check(ScriptCompilerSupport.TryLocateRoslyn(root, true, out string dotnet, out string csc, out _), "Windows layout found.");
            Equal("dotnet.exe", Path.GetFileName(dotnet), "Windows host is dotnet.exe.");
            Equal("csc.dll", Path.GetFileName(csc), "csc.dll path.");
            Check(ScriptCompilerSupport.TryLocateRoslyn(root, false, out dotnet, out _, out _), "Unix layout found.");
            Equal("dotnet", Path.GetFileName(dotnet), "Unix host is dotnet.");

            File.Delete(Path.Combine(root, "NetCoreRuntime", "dotnet"));
            Check(!ScriptCompilerSupport.TryLocateRoslyn(root, false, out _, out _, out reason), "Missing Unix host.");
            Check(reason.Contains("NetCoreRuntime"), "Reason names the host: " + reason);

            Check(!ScriptCompilerSupport.TryLocateRoslyn("", true, out _, out _, out _), "Empty contents path.");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void LineBreaks()
    {
        Equal(1, ScriptCompilerSupport.CountLineBreaks("a\r\nb"), "CRLF counts once.");
        Equal(2, ScriptCompilerSupport.CountLineBreaks("a\n\rb"), "LF then CR counts twice.");
        Equal(1, ScriptCompilerSupport.CountLineBreaks("\u2028"), "U+2028 counts.");
        Equal(1, ScriptCompilerSupport.CountLineBreaks("\u2029"), "U+2029 counts.");
        Equal(1, ScriptCompilerSupport.CountLineBreaks("\u0085"), "U+0085 counts.");
        Equal(1, ScriptCompilerSupport.CountLineBreaks("\r"), "Lone CR counts.");
        Equal(3, ScriptCompilerSupport.CountLineBreaks("a\nb\nc\n"), "LF lines.");
        Equal(0, ScriptCompilerSupport.CountLineBreaks(""), "Empty text.");
        Equal(0, ScriptCompilerSupport.CountLineBreaks(null), "Null text.");
    }

    private static void SourceAndErrors()
    {
        string code = "int a = 1;\nint b = a + 1;\nreturn a + b;";
        string members = "static int Helper() {\n  return 2; }";
        string source = ScriptCompilerSupport.BuildSource(code, new List<string> { "UnityEditor.SceneManagement" }, members,
                                                          out int lineOffset, out int membersOffset);
        var lines = source.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

        Equal("int a = 1;", lines[lineOffset], "Line lineOffset+1 (1-based) is the first line of code.");
        Equal("    public static object Execute() {", lines[lineOffset - 1], "The line before code is Execute().");
        Check(lines.Contains("using UnityEditor.SceneManagement;"), "Extra using emitted.");
        Equal("static int Helper() {", lines[membersOffset], "Line membersOffset+1 (1-based) is the first line of members.");
        Equal("return a + b;", lines[lineOffset + 2], "Last line of code.");
        Equal("      return null;", lines[lineOffset + 3], "Automatic return null follows code even when code returns.");
        Equal("    }", lines[lineOffset + 4], "Execute() closes after the automatic return.");

        string noReturn = ScriptCompilerSupport.BuildSource("Debug.Log(1);", null, "", out int off2, out int mem2);
        Check(noReturn.Contains("      return null;"), "Automatic return null when code has no return.");
        Equal(-1, mem2, "No members gives membersOffset -1.");

        // A return only inside a local function must not suppress the automatic return.
        string localOnly = ScriptCompilerSupport.BuildSource("int F() { return 1; }\nF();", null, "", out int off5, out _);
        var localLines = localOnly.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        Equal("      return null;", localLines[off5 + 2], "Automatic return null after a local function's return.");

        // Reference-set keys ignore order, duplicates and slash direction.
        string k1 = ScriptCompilerSupport.ReferenceSetKey(new[] { "C:/a/X.dll", "C:/b/Y.dll" });
        string k2 = ScriptCompilerSupport.ReferenceSetKey(new[] { "C:/b/Y.dll", "C:/a/X.dll", "C:/a/X.dll", null, "" });
        string k3 = ScriptCompilerSupport.ReferenceSetKey(new[] { "C:/a/X.dll", "C:/b/Y.dll", "C:/c/Z.dll" });
        Equal(k1, k2, "ReferenceSetKey is order- and duplicate-insensitive.");
        Check(k1 != k3, "ReferenceSetKey differs when a reference is added.");
        Equal("", ScriptCompilerSupport.ReferenceSetKey(null), "ReferenceSetKey of null is empty.");

        // A usings entry carrying a newline writes two lines; the offset follows.
        ScriptCompilerSupport.BuildSource("return 1;", new List<string> { "A\nB" }, "", out int off3, out _);
        ScriptCompilerSupport.BuildSource("return 1;", new List<string> { "A" }, "", out int off4, out _);
        Equal(off4 + 1, off3, "A newline inside a usings entry shifts the offset.");

        var refs = new List<string> { "UnityEngine.CoreModule", "netstandard", "System.Core" };
        var diags = new List<Diag>
        {
            new Diag { Id = "CS0103", Message = "The name 'x' does not exist", Line = lineOffset + 2, Column = 5 },
            new Diag { Id = "CS1002", Message = "; expected", Line = membersOffset + 1, Column = 1 },
            new Diag { Id = "CS0161", Message = "'DynamicScript.Execute()': not all code paths return a value", Line = lineOffset, Column = 26 },
            new Diag { Id = "CS0006", Message = "Metadata file 'nonexist.dll' could not be found" },
            new Diag { Id = "CS0168", Message = "unused", Line = lineOffset + 1, IsWarning = true },
        };
        string text = ScriptCompilerSupport.FormatCompileErrors(diags, lineOffset, membersOffset, refs, null);
        var outLines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Equal("Compile Error:", outLines[0], "Header.");
        Check(outLines.Contains("  Line 2: The name 'x' does not exist"), "Code error renumbered:\n" + text);
        Check(outLines.Contains("  members line 1: ; expected"), "Members error renumbered:\n" + text);
        Check(text.Contains("Execute() must return a value") && text.Contains("braces"),
              "CS0161 in the preamble gets the return hint:\n" + text);
        Check(!text.Contains("check `usings`"), "CS0161 does not get the usings hint.");
        Check(outLines.Contains("  CS0006: Metadata file 'nonexist.dll' could not be found"), "Unlocated error shown as-is:\n" + text);
        Check(!text.Contains("unused"), "Warnings are not listed.");
        Check(!text.Contains("Referenced assemblies"), "No reference list without a missing type.");

        var preamble = new List<Diag> { new Diag { Id = "CS0246", Message = "The type or namespace name 'Foo' could not be found", Line = 3 } };
        string missing = ScriptCompilerSupport.FormatCompileErrors(preamble, lineOffset, membersOffset, refs, "NOTE-LINE");
        Check(missing.Contains("(in the generated preamble, not in your code)") && missing.Contains("check `usings`"),
              "A preamble error keeps the usings hint:\n" + missing);
        Check(missing.Contains("Referenced assemblies were:") && missing.Contains("System.Core, UnityEngine.CoreModule, netstandard"),
              "CS0246 lists the referenced names, ordinal order:\n" + missing);
        Check(missing.TrimEnd().EndsWith("NOTE-LINE"), "The compiler note comes last.");

        var cs0012 = new List<Diag> { new Diag { Id = "CS0012", Message = "The type 'ISet<>' is defined in an assembly that is not referenced.", Line = lineOffset + 1 } };
        Check(ScriptCompilerSupport.FormatCompileErrors(cs0012, lineOffset, -1, refs, null).Contains("Referenced assemblies were:"),
              "CS0012 also triggers the missing-type hint.");
    }

    // ── live compile against a real editor (opt-in) ─────────────────────────

    private static string Live()
    {
        string data = Environment.GetEnvironmentVariable("UNITYAGENT_UNITY_DATA");
        if (string.IsNullOrEmpty(data)) return " (live compile skipped: UNITYAGENT_UNITY_DATA not set)";

        bool isWindows = Path.DirectorySeparatorChar == '\\';
        Check(ScriptCompilerSupport.TryLocateRoslyn(data, isWindows, out string dotnet, out string csc, out string reason),
              "Roslyn found under UNITYAGENT_UNITY_DATA: " + reason);

        string mono = Path.Combine(data, "MonoBleedingEdge", "lib", "mono", isWindows ? "unityjit-win32" : "unityjit-linux");
        var refs = new List<string>
        {
            Path.Combine(mono, "mscorlib.dll"),
            Path.Combine(mono, "System.dll"),
            Path.Combine(mono, "System.Core.dll"),
        };
        refs.AddRange(Directory.GetFiles(Path.Combine(mono, "Facades"), "*.dll"));
        string unityEngine = Path.Combine(data, "Managed", "UnityEngine");
        refs.Add(Path.Combine(unityEngine, "UnityEngine.CoreModule.dll"));

        // The generated source needs UnityEngine/UnityEditor namespaces for its usings; the editor modules
        // are referenced so the preamble compiles exactly as it does in Unity.
        refs.Add(Path.Combine(unityEngine, "UnityEditor.CoreModule.dll"));

        string code = "int Twice(int x) => x * 2;\nVector3 v = default;\nvar t = (1,2,3,4,5,6,7,8,9);\nvar set = new HashSet<string>();\nreturn Twice(t.Item9) + v.x;";
        string source = ScriptCompilerSupport.BuildSource(code, null, "", out int lineOffset, out int membersOffset);
        // A work root with non-ASCII and spaces: the rsp, the source and the quoted @rsp must cope.
        string workRoot = Path.Combine(Path.GetTempPath(), "UnityAgent テスト (1)");
        var ok = ScriptCompilerSupport.CompileWithRoslyn(dotnet, csc, source, refs, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.Succeeded, ok.Status,
              "C# 9.0 features compile. " + ok.FailureReason + "\n" + ok.RawOutput);
        Check(ok.AssemblyBytes != null && ok.AssemblyBytes.Length > 0, "Assembly bytes returned.");

        string bad = ScriptCompilerSupport.BuildSource("int a = 1;\nint b = undefinedThing;\nreturn a;", null,
                                                       "static int H() {\n  return nope; }", out lineOffset, out membersOffset);
        var fail = ScriptCompilerSupport.CompileWithRoslyn(dotnet, csc, bad, refs, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.CompileErrors, fail.Status, "A typo is a compile error.\n" + fail.RawOutput);
        string text = ScriptCompilerSupport.FormatCompileErrors(fail.Diagnostics, lineOffset, membersOffset, new string[0], null);
        Check(text.Contains("  Line 2: The name 'undefinedThing' does not exist in the current context"), "Code line number:\n" + text);
        Check(text.Contains("  members line 2: The name 'nope' does not exist in the current context"), "Members line number:\n" + text);

        // A value-returning local function with no outer return compiles: the automatic return covers it.
        string localReturn = ScriptCompilerSupport.BuildSource("int F() { return 1; }\nF();", null, "", out lineOffset, out membersOffset);
        var localOk = ScriptCompilerSupport.CompileWithRoslyn(dotnet, csc, localReturn, refs, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.Succeeded, localOk.Status,
              "return only in a local function compiles.\n" + localOk.RawOutput);

        // Code that already returns makes the automatic return unreachable: a warning (CS0162), not an error.
        Equal(ScriptCompilerSupport.RoslynStatus.Succeeded, ok.Status, "Unreachable automatic return is only a warning.");
        Check(ok.Diagnostics.Where(d => !d.IsWarning).Count() == 0, "No errors when code ends in a return:\n" + ok.RawOutput);

        // Unbalanced braces push the automatic return outside Execute(): CS0161 gets the hint.
        string unbalanced = ScriptCompilerSupport.BuildSource("if (true) { Debug.Log(1); }}\nstatic object G() {", null, "",
                                                              out lineOffset, out membersOffset);
        var cs0161 = ScriptCompilerSupport.CompileWithRoslyn(dotnet, csc, unbalanced, refs, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.CompileErrors, cs0161.Status, "Unbalanced braces are a compile error.\n" + cs0161.RawOutput);
        string hint = ScriptCompilerSupport.FormatCompileErrors(cs0161.Diagnostics, lineOffset, membersOffset, new string[0], null);
        Check(hint.Contains("Execute() must return a value"), "CS0161 hint from the real compiler:\n" + hint);

        var missingRef = new List<string>(refs) { Path.Combine(workRoot, "nonexist.dll") };
        var env = ScriptCompilerSupport.CompileWithRoslyn(dotnet, csc, source, missingRef, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.ReferenceErrors, env.Status, "A missing reference file is a reference-set error.\n" + env.RawOutput);
        Check(env.FailureReason.Contains("CS0006"), "Reason names CS0006: " + env.FailureReason);

        var gone = ScriptCompilerSupport.CompileWithRoslyn(Path.Combine(workRoot, "no-dotnet.exe"), csc, source, refs, isWindows, 60000, workRoot);
        Equal(ScriptCompilerSupport.RoslynStatus.Unavailable, gone.Status, "A host that cannot start is Unavailable.");

        try { Directory.Delete(workRoot, true); } catch { }
        return " (live compile ran against " + data + ")";
    }
}
