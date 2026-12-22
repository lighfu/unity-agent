using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.SDK;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static class VRChatTestWearTools
    {
        static bool busy;

        [AgentTool(@"Automatically wear an unpublished SDK Test Avatar in a Windows desktop VRChat
Local Test world. Pass the .vrca fileName from a successful GetVRChatBuildTestResult (no directory).
clientPort is that client's OSC input port. expectedParameters is a comma-separated list of
distinctive OSC output names to verify. The helper moves focus and the mouse, opens the SDK
Test Avatars menu, reads the selected name using Windows OCR and clicks Apply. Requires a
1280x800 desktop BuildAndRun .vrcw session, OSCQuery and the TestPlay Python environment.
Checks the client log and OSCQuery. Already wearing does not confirm a particular rebuild.
Do not operate other apps while the menu is being controlled.",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator WearVRChatTestAvatar(string fileName, int clientPort = 19000,
            string expectedParameters = "")
            => RunClient(fileName, clientPort, expectedParameters, "wear", 0);

        [AgentTool(@"Inspect the latest local SDK avatar switch, initialization and expression errors
by matching the VRChat client log with OSCQuery. Does not operate the UI or change parameters.
Pass the expected .vrca filename and up to 32 comma-separated OSC parameter names.
sampleSeconds (0..10) observes value changes at roughly 5 Hz. Short transitions can be missed.
The report distinguishes missing parameters, ID echoes, duplicate definitions and collider warnings.
Requires the local TestPlay Python environment and a desktop Local Test session.",
            Category = "VRChat Publishing", Risk = ToolRisk.Safe)]
        public static IEnumerator InspectVRChatTestAvatar(string fileName, string expectedParameters = "",
            int clientPort = 19000, int sampleSeconds = 0)
            => RunClient(fileName, clientPort, expectedParameters, "inspect", sampleSeconds);

        [AgentTool(@"Capture a PNG from the local TestPlay tracking camera world. Requires the
TrackedAvatarCamera world sample and an unobscured in-game view with menus closed.
The body and face cameras track the local avatar, independent of desktop view direction.
view: both (default), body, or face. Confirms the SDK avatar by file name, client log,
OSCQuery and optional comma-separated parameter names. Returns a new local PNG path.",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator CaptureVRChatTestAvatar(string fileName, string view = "both",
            int clientPort = 19000, string expectedParameters = "")
            => RunClient(fileName, clientPort, expectedParameters, "capture", 0, view);

        [AgentTool(@"Start a second desktop client using an unused, signed-in VRChat profile.
Requires a hidden local TrackedAvatarCamera world on clientPort with OSC enabled.
Waits for distinct viewer and target IDs. On timeout or rejection the window may remain open.",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator StartVRChatTestObserver(int profile, int clientPort = 19000, int observerPort = 19010)
            => RunClient("", clientPort, "", "join", 0, profile: profile, observerPort: observerPort);

        [AgentTool(@"Capture the first player's avatar as actually rendered by the second desktop
client in a local TrackedAvatarCamera world. Pass the observer OSC port, not the subject's.
view: both, body or face. Returns local PNG path and numeric viewer and target IDs.
Unpublished SDK Test Avatars are local only. This image cannot verify their identity.",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator CaptureVRChatRemotePlayer(int clientPort = 19010, string view = "both")
            => RunClient("", clientPort, "", "observe", 0, view);

        static IEnumerator RunClient(string fileName, int clientPort, string expectedParameters,
            string operation, int sampleSeconds, string view = "both", int profile = 0, int observerPort = 0)
        {
            if (sampleSeconds < 0 || sampleSeconds > 10)
            {
                yield return "Error: sampleSeconds must be 0..10.";
                yield break;
            }
            if (Application.platform != RuntimePlatform.WindowsEditor)
            {
                yield return "Error: Windows Editor required.";
                yield break;
            }
            bool needsFile = operation != "observe" && operation != "join";
            if (busy || clientPort < 1024 || clientPort > 65535 || (needsFile && (string.IsNullOrWhiteSpace(fileName)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !fileName.EndsWith(".vrca", StringComparison.OrdinalIgnoreCase))))
            {
                yield return busy ? "Error: Another Test Play operation is running." :
                    "Error: Supply a .vrca filename without directories and a clientPort in 1024..65535.";
                yield break;
            }
            var python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AjisaiFlow", "UnityAgent", "TestPlay", "Scripts", "python.exe");
            string helper = Path.Combine(PackagePaths.PackageRoot, "Editor", "Python~", "test_play.py");
            if (!File.Exists(python) || !File.Exists(helper))
            {
                yield return "Error: Install the TestPlay environment per README.ja.md. Required: " + python + " and " + helper;
                yield break;
            }
            var markers = (expectedParameters ?? "").Split(',').Select(s => s.Trim())
                .Where(s => s.Length > 0).Distinct().Select(JNode.Str).ToArray();
            if (operation != "wear" && markers.Length > 32)
            {
                yield return "Error: Inspect at most 32 parameters at once.";
                yield break;
            }
            var request = JNode.Obj(("port", JNode.Num(clientPort)),
                ("profile", JNode.Num(profile)), ("observerPort", JNode.Num(observerPort)),
                ("operation", JNode.Str(operation)), ("view", JNode.Str(view)), ("seconds", JNode.Num(sampleSeconds)),
                ("name", JNode.Str(Path.GetFileNameWithoutExtension(fileName))),
                ("markers", JNode.Arr(markers))).ToJson();
            var utf8 = new UTF8Encoding(false);
            var info = new ProcessStartInfo(python, "-I \"" + helper + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
            };
            busy = true;
            try
            {
                using (var process = Process.Start(info))
                {
                    try
                    {
                        var output = process.StandardOutput.ReadToEndAsync();
                        var error = process.StandardError.ReadToEndAsync();
                        var bytes = utf8.GetBytes(request);
                        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        process.StandardInput.Close();
                        var clock = Stopwatch.StartNew();
                        while (!process.HasExited || !output.IsCompleted || !error.IsCompleted)
                        {
                            if (clock.Elapsed.TotalSeconds > 52)
                            {
                                yield return "Error: Test Play operation timed out.";
                                yield break;
                            }
                            yield return null;
                        }
                        string reply = output.Result.Trim();
                        if (process.ExitCode != 0 && !reply.StartsWith("Error:", StringComparison.Ordinal))
                            reply = "Error: Test Play operation failed. " + error.Result.Trim();
                        yield return reply;
                    }
                    finally
                    {
                        if (!process.HasExited) process.Kill();
                    }
                }
            }
            finally { busy = false; }
        }
    }
}
