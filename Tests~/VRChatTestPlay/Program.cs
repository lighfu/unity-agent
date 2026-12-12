using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AjisaiFlow.UnityAgent.Editor.MCP;
using static AjisaiFlow.UnityAgent.Editor.Tools.VRChatTestPlayTools;

namespace UnityEngine
{
    enum RuntimePlatform { WindowsEditor }
    static class Application
    {
        public static RuntimePlatform platform => RuntimePlatform.WindowsEditor;
        public static bool isBatchMode => false;
        public static void OpenURL(string url) => throw new Exception("unexpected launch");
    }
}
namespace UnityEditor
{
    static class AssemblyReloadEvents { public static Action beforeAssemblyReload; }
    static class EditorApplication { public static Action update, quitting; }
}

class Program
{
    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Test failed: " + GetVRChatTestPlayState());
    }

    static void Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--local-wear")
        {
            var job = AjisaiFlow.UnityAgent.Editor.Tools.VRChatTestWearTools.WearVRChatTestAvatar(
                args[1], 19000, args[2]);
            while (job.MoveNext())
            {
                if (job.Current is string reply)
                {
                    Console.WriteLine(reply);
                    if (reply.StartsWith("Error:")) Environment.ExitCode = 1;
                }
                else System.Threading.Thread.Sleep(30);
            }
            return;
        }
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 9000));
        client.Client.ReceiveTimeout = 1500;
        void Send(byte[] bytes) => client.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, 9001));
        JNode State() => JNode.Parse(GetVRChatTestPlayState());
        Check(StartVRChatTestPlay().StartsWith("Listening"));
        try
        {
            Check(StartVRChatTestPlay().StartsWith("Error"));
            Check(SetVRChatTestPlayParameter("*", "Int", "1").StartsWith("Error"));
            Check(SetVRChatTestPlayParameter("X", "Float", "NaN").StartsWith("Error"));
            int count = 0;
            foreach (var (name, type, value, suffix) in new[] {
                ("A", "Bool", "true", "2C540000"), ("B", "Int", "-2", "2C690000FFFFFFFE"),
                ("C", "Float", "0.5", "2C6600003F000000") })
            {
                Check(SetVRChatTestPlayParameter(name, type, value).StartsWith("Sent"));
                IPEndPoint from = null;
                var packet = client.Receive(ref from);
                Check(Encoding.UTF8.GetString(packet, 0, 20) == "/avatar/parameters/" + name);
                Check(Convert.ToHexString(packet.AsSpan(24)) == suffix);
                Send(packet);
                count++;
                Check(System.Threading.SpinWait.SpinUntil(() => State()["messages"].AsInt == count, 1500));
            }
            var values = State()["parameters"];
            Check(values[0]["value"].AsBool && values[1]["value"].AsInt == -2 && values[2]["value"].AsNumber == .5);
            Check(JNode.Parse(GetVRChatTestPlayState("", 1, 1))["nextOffset"].AsInt == 2);
            Send(new byte[] { 255, 0, 0, 0 });
            Send(Encoding.UTF8.GetBytes("#bundle\0" + new string('\0', 8) + "\0\0\0\u0018/avatar/change\0\0,s\0\0abc\0"));
            Check(System.Threading.SpinWait.SpinUntil(() => State()["avatarId"].AsString == "abc", 1500));
            Check(State()["total"].AsInt == 0);
            const string target = "avtr_12345678-1234-1234-1234-123456789abc";
            Check(SwitchVRChatTestPlayAvatar("wrong").StartsWith("Error"));
            Check(SwitchVRChatTestPlayAvatar(target).StartsWith("Requested"));
            IPEndPoint sender = null;
            var request = client.Receive(ref sender);
            Check(Encoding.UTF8.GetString(request) == "/avatar/change\0\0,s\0\0" + target + "\0\0\0");
            Check(!State()["matchingIdReported"].AsBool);
            Send(request);
            Check(System.Threading.SpinWait.SpinUntil(() => State()["matchingIdReported"].AsBool, 1500));
            Check(SwitchVRChatTestPlayAvatar(target).StartsWith("Requested"));
            client.Receive(ref sender);
            Check(!State()["matchingIdReported"].AsBool);
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload();
            Check(!State()["listening"].AsBool && UnityEditor.EditorApplication.update == null);
            Check(StartVRChatTestPlay().StartsWith("Listening"));
        }
        finally { StopVRChatTestPlay(); }
        using var released = new UdpClient(new IPEndPoint(IPAddress.Loopback, 9001));
        Check(StartVRChatTestPlay().StartsWith("Error"));
        Check(StartVRChatTestPlay(false, 19001, 19001).StartsWith("Error"));
        Check(StartVRChatTestPlay(false, -1, 19000).StartsWith("Error"));
        using var alternate = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        alternate.Client.ReceiveTimeout = 1500;
        int port = ((IPEndPoint)alternate.Client.LocalEndPoint).Port;
        Check(StartVRChatTestPlay(false, 19011, port).StartsWith("Listening"));
        try
        {
            Check(State()["clientPort"].AsInt == port && State()["listenPort"].AsInt == 19011);
            Check(SetVRChatTestPlayParameter("Smile", "Bool", "false").StartsWith("Sent"));
            IPEndPoint source = null;
            var payload = alternate.Receive(ref source);
            Check(source.Port == 19011);
            alternate.Send(payload, payload.Length, source);
            Check(System.Threading.SpinWait.SpinUntil(() => State()["messages"].AsInt == 1, 1500));
        }
        finally { StopVRChatTestPlay(); }
        Console.WriteLine("VRChat Test Play loopback passed");
    }
}

namespace AjisaiFlow.UnityAgent.Editor
{
    static class PackagePaths
    {
        internal static string PackageRoot => System.IO.Directory.GetCurrentDirectory();
    }
}
