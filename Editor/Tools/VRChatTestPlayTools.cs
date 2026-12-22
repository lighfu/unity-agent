using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static class VRChatTestPlayTools
    {
        const string Category = "VRChat Publishing";
        const string Prefix = "/avatar/parameters/";
        const string LaunchUrl = "steam://run/438100//--no-vr%20--watch-avatars%20--enable-debug-gui/";
        static IPEndPoint client;
        static readonly Dictionary<string, JNode> Values = new Dictionary<string, JNode>(StringComparer.Ordinal);
        static readonly byte[] Buffer = new byte[65536];
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static Socket listener;
        static string avatarId, lastError, requestedAvatar;
        static int changesAtRequest;
        static int changes, messages, dropped;
        static DateTime lastReceived;

        [AgentTool(@"Prepare VRChat avatar TestBuild Play on Windows before StartVRChatBuildTest.
Listen on loopback for VRChat OSC. Match --osc=clientPort:127.0.0.1:listenPort (default 9000/9001). launchClient=true requests a normal Steam desktop launch
with --watch-avatars and debug GUI if VRChat is closed. This may connect online.
Enable OSC in VRChat. Existing clients keep their launch settings. Use WearVRChatTestAvatar in a
local BuildAndRun test world, or select the SDK Test Avatar and Apply manually. Poll GetVRChatTestPlayState. No build or upload is started here.",
            Category = Category, Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static string StartVRChatTestPlay(bool launchClient = false, int listenPort = 9001, int clientPort = 9000)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor || Application.isBatchMode)
                return "Error: Test Play requires an interactive Windows editor.";
            if (listenPort < 1024 || listenPort > 65535 || clientPort < 1024 || clientPort > 65535 || clientPort == listenPort)
                return "Error: Choose distinct UDP ports in 1024..65535.";
            if (listener != null) return "Error: Already listening. Use GetVRChatTestPlayState or StopVRChatTestPlay.";
            try
            {
                listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    { Blocking = false, ExclusiveAddressUse = true };
                listener.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
                client = new IPEndPoint(IPAddress.Loopback, clientPort);
                bool launch = launchClient && !ClientRunning();
                if (launch) Application.OpenURL(listenPort == 9001 && clientPort == 9000 ? LaunchUrl :
                    LaunchUrl.TrimEnd('/') + $"%20--osc={clientPort}:127.0.0.1:{listenPort}/");
                lastError = null;
                EditorApplication.update += Pump;
                AssemblyReloadEvents.beforeAssemblyReload += Close;
                EditorApplication.quitting += Close;
                return $"Listening on 127.0.0.1:{listenPort}. Client port {clientPort}. " +
                    (launch ? "Steam launch requested. Accept any launch prompt. " : "Client launch unchanged. ") +
                    "Enable OSC in VRChat, then use StartVRChatBuildTest and GetVRChatBuildTestResult. " +
                    "Apply the SDK Test Avatar if needed. Check GetVRChatTestPlayState for OSC observations.";
            }
            catch (Exception ex)
            {
                Close();
                return $"Error: Could not start Test Play. Check UDP {listenPort} and Steam. " + ex.Message;
            }
        }

        static bool ClientRunning()
        {
            var processes = Process.GetProcessesByName("VRChat");
            foreach (var process in processes) process.Dispose();
            return processes.Length != 0;
        }

        [AgentTool(@"Read VRChat Test Play OSC observations since the last /avatar/change.
VRChat can echo even rejected IDs. Neither avatarId nor matchingIdReported confirms a switch.
Only received parameters appear. UDP observations may be stale and do not prove a particular
build was loaded. Filter by case-sensitive substring. Page with offset and limit (1..200).",
            Category = Category, Risk = ToolRisk.Safe)]
        public static string GetVRChatTestPlayState(string filter = "", int offset = 0, int limit = 50)
        {
            if (offset < 0 || limit < 1 || limit > 200) return "Error: offset must be >= 0 and limit 1..200.";
            Pump();
            var names = Values.Keys.Where(n => n.Contains(filter ?? "")).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var page = names.Skip(offset).Take(limit).Select(n => JNode.Obj(
                ("name", JNode.Str(n)), ("value", Values[n]))).ToArray();
            return JNode.Obj(
                ("listenPort", listener == null ? JNode.NullNode : JNode.Num(((IPEndPoint)listener.LocalEndPoint).Port)),
                ("clientPort", client == null ? JNode.NullNode : JNode.Num(client.Port)),
                ("listening", JNode.Bool(listener != null)), ("clientRunning", JNode.Bool(ClientRunning())),
                ("error", lastError == null ? JNode.NullNode : JNode.Str(lastError)),
                ("avatarId", avatarId == null ? JNode.NullNode : JNode.Str(avatarId)),
                ("requestedAvatarId", requestedAvatar == null ? JNode.NullNode : JNode.Str(requestedAvatar)),
                ("matchingIdReported", JNode.Bool(requestedAvatar != null && changes > changesAtRequest &&
                    string.Equals(avatarId, requestedAvatar, StringComparison.OrdinalIgnoreCase))),
                ("avatarChanges", JNode.Num(changes)), ("messages", JNode.Num(messages)),
                ("lastReceivedUtc", messages == 0 ? JNode.NullNode : JNode.Str(lastReceived.ToString("O"))),
                ("droppedParameters", JNode.Num(dropped)), ("total", JNode.Num(names.Length)),
                ("nextOffset", offset + page.Length < names.Length ? JNode.Num(offset + page.Length) : JNode.NullNode),
                ("parameters", JNode.Arr(page))).ToJson();
        }

        [AgentTool(@"Ask VRChat to switch avatars via OSC /avatar/change. Requires StartVRChatTestPlay.
Use an accessible avtr_ UUID (favorites, recent, purchased in VRChat or uploaded). An unpublished
SDK test ID may be rejected. This can change the active online avatar. Poll GetVRChatTestPlayState
for matchingIdReported and check target-specific parameters. A matching ID in either UDP OSC or OSCQuery
does not establish that the target loaded.", Category = Category, Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static string SwitchVRChatTestPlayAvatar(string avatarId)
        {
            if (listener == null) return "Error: Call StartVRChatTestPlay first.";
            if (avatarId == null || avatarId.Length != 41 || !avatarId.StartsWith("avtr_", StringComparison.Ordinal)
                || !Guid.TryParseExact(avatarId.Substring(5), "D", out var id) || id == Guid.Empty)
                return "Error: Expected avtr_ followed by a non-empty UUID.";
            Pump();
            if (listener == null) return "Error: " + lastError;
            string target = "avtr_" + id.ToString("D");
            var packet = new List<byte>();
            WriteString(packet, "/avatar/change");
            WriteString(packet, ",s");
            WriteString(packet, target);
            try
            {
                listener.SendTo(packet.ToArray(), client);
                requestedAvatar = target;
                changesAtRequest = changes;
                return $"Requested {target}. Check GetVRChatTestPlayState for matchingIdReported and expected parameters.";
            }
            catch (SocketException ex) { return "Error: " + ex.Message; }
        }

        [AgentTool(@"Send one literal avatar parameter via OSC to the configured loopback port during Test Play.
Use type Bool, Int or Float and a string value. Affects the currently worn avatar, which may
be online. Verify the avatar first. Delivery and application are not guaranteed.",
            Category = Category, Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static string SetVRChatTestPlayParameter(string name, string type, string value)
        {
            if (listener == null) return "Error: Call StartVRChatTestPlay first.";
            if (string.IsNullOrWhiteSpace(name) || name.Length > 256 ||
                name.Any(c => char.IsControl(c) || "*?[]{},#".Contains(c)) || name.Contains("//"))
                return "Error: Expected a literal parameter name (1..256 characters).";
            var packet = new List<byte>();
            WriteString(packet, Prefix + name);
            switch (type?.ToLowerInvariant())
            {
                case "bool" when bool.TryParse(value, out var b):
                    WriteString(packet, b ? ",T" : ",F");
                    break;
                case "int" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i):
                    WriteString(packet, ",i");
                    packet.AddRange(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(i)));
                    break;
                case "float" when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
                    && !float.IsNaN(f) && !float.IsInfinity(f):
                    WriteString(packet, ",f");
                    packet.AddRange(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(BitConverter.SingleToInt32Bits(f))));
                    break;
                default: return "Error: Expected Bool (true/false), Int or finite Float.";
            }
            try
            {
                listener.SendTo(packet.ToArray(), client);
                return "Sent via OSC. Check GetVRChatTestPlayState for observed values.";
            }
            catch (SocketException ex) { return "Error: " + ex.Message; }
        }

        static void WriteString(List<byte> packet, string text)
        {
            packet.AddRange(Encoding.UTF8.GetBytes(text));
            do packet.Add(0); while (packet.Count % 4 != 0);
        }

        [AgentTool("Release the Test Play OSC port and clear observations. Leaves VRChat running.",
            Category = Category, Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static string StopVRChatTestPlay()
        {
            Close();
            return "Test Play listener stopped. VRChat was left unchanged.";
        }

        static void Close()
        {
            EditorApplication.update -= Pump;
            AssemblyReloadEvents.beforeAssemblyReload -= Close;
            EditorApplication.quitting -= Close;
            listener?.Dispose();
            listener = null;
            client = null;
            Values.Clear();
            avatarId = lastError = requestedAvatar = null;
            changesAtRequest = 0;
            messages = changes = dropped = 0;
        }

        // Bound work per editor tick. No background thread survives a domain reload.
        static void Pump()
        {
            if (listener == null) return;
            try
            {
                for (int i = 0; i < 128 && listener.Poll(0, SelectMode.SelectRead); i++)
                {
                    int size = listener.Receive(Buffer);
                    try { ReadPacket(0, size, 0); }
                    catch (DecoderFallbackException) { /* malformed UTF-8 */ }
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock ||
                ex.SocketErrorCode == SocketError.ConnectionReset) { }
            catch (SocketException ex)
            {
                Close();
                lastError = ex.Message;
            }
        }

        static string ReadString(ref int pos, int end)
        {
            if (pos >= end) return null;
            int zero = Array.IndexOf(Buffer, (byte)0, pos, end - pos);
            if (zero < 0 || zero - pos > 1024) return null;
            string result = Utf8.GetString(Buffer, pos, zero - pos);
            pos = (zero + 4) & ~3;
            return pos <= end ? result : null;
        }

        static int ReadInt(int pos) => IPAddress.NetworkToHostOrder(BitConverter.ToInt32(Buffer, pos));

        static void ReadPacket(int pos, int end, int depth)
        {
            if (depth > 4 || end % 4 != 0) return;
            string address = ReadString(ref pos, end);
            if (address == "#bundle")
            {
                pos += 8; // timetag
                while (pos + 4 <= end)
                {
                    int length = ReadInt(pos);
                    pos += 4;
                    if (length <= 0 || length > end - pos || length % 4 != 0) return;
                    ReadPacket(pos, pos + length, depth + 1);
                    pos += length;
                }
                return;
            }
            string tag = ReadString(ref pos, end);
            if (address == "/avatar/change" && tag == ",s")
            {
                string id = ReadString(ref pos, end);
                if (string.IsNullOrEmpty(id) || pos != end) return;
                avatarId = id;
                changes++;
                Values.Clear();
                dropped = 0;
            }
            else if (address != null && address.StartsWith(Prefix, StringComparison.Ordinal) && address.Length > Prefix.Length)
            {
                string name = address.Substring(Prefix.Length);
                JNode value;
                switch (tag)
                {
                    case ",T" when pos == end: value = JNode.Bool(true); break;
                    case ",F" when pos == end: value = JNode.Bool(false); break;
                    case ",i" when pos + 4 == end: value = JNode.Num(ReadInt(pos)); break;
                    case ",f" when pos + 4 == end:
                        float f = BitConverter.Int32BitsToSingle(ReadInt(pos));
                        if (float.IsNaN(f) || float.IsInfinity(f)) return;
                        value = JNode.Num(f);
                        break;
                    default: return;
                }
                if (Values.Count >= 2048 && !Values.ContainsKey(name)) { dropped++; return; }
                Values[name] = value;
            }
            else return;
            messages++;
            lastReceived = DateTime.UtcNow;
        }
    }
}
