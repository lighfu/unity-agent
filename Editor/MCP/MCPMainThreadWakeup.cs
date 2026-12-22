using System;
using System.Reflection;
using System.Threading;
using UnityEditor;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// Keeps Bridge startup, reconnects and tool coroutines moving when the editor is idle or
    /// unfocused. Only signals Unity's native event loop; all Unity work stays on update's thread.
    /// </summary>
    internal static class MCPMainThreadWakeup
    {
        const int TickIntervalMs = 200;
        // Written from the main thread (Start) or any thread (TrySignalTick). The race is benign:
        // both sides build an equivalent delegate for the same static method.
        static volatile Action _signalTick;
        static Timer _timer;
        static volatile bool _running;
        static int _failureLogged;

        // Start/Stop are main-thread-only. SignalTick is explicitly [ThreadSafe] in Unity's
        // EditorApplication bindings (2022.3), unlike QueuePlayerLoopUpdate/RepaintAllViews.
        // It is internal, so resolve it once and keep the ordinary update path as a fallback.
        internal static void Start()
        {
            if (_running) return;
            _timer?.Dispose();
            _timer = null;
            try
            {
                if (ResolveSignalTick(out var error) == null) throw error;
                _running = true;
                _timer = new Timer(_ => RequestTick(), null, 0, TickIntervalMs);
            }
            catch (Exception ex)
            {
                _running = false;
                LogFailure(ex);
            }
        }

        internal static void Stop()
        {
            _running = false;
            _timer?.Dispose();
            _timer = null;
        }

        /// <summary>Safe on socket/Timer threads. Does not execute callbacks or steal focus.</summary>
        internal static void RequestTick()
        {
            if (!_running) return;
            try { _signalTick(); }
            catch (Exception ex)
            {
                // A future Unity version may remove the native entry point. Do not let an
                // exception on a Timer thread terminate the editor, or log every 200 ms.
                _running = false;
                LogFailure(ex);
            }
        }

        /// <summary>
        /// One explicit wakeup request, independent of the 200 ms timer: it works while the timer is
        /// stopped (MCP disabled, the in-editor chat, or Start() having given up after a failure).
        /// Safe on any thread. Never runs callbacks itself and never steals focus — it only asks
        /// Unity's native loop for an editor update. Does not change <c>_running</c> and does not log;
        /// on failure it returns false and the caller reports <paramref name="error"/>.
        /// </summary>
        internal static bool TrySignalTick(out string error)
        {
            var signal = ResolveSignalTick(out var resolveError);
            if (signal == null)
            {
                error = resolveError?.Message ?? "EditorApplication.SignalTick is unavailable";
                return false;
            }
            try
            {
                signal();
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Looks up the internal <c>EditorApplication.SignalTick</c> once and caches it. Returns null
        /// (with the reason) when this Unity version does not have it.
        /// </summary>
        static Action ResolveSignalTick(out Exception error)
        {
            error = null;
            var cached = _signalTick;
            if (cached != null) return cached;
            try
            {
                var method = typeof(EditorApplication).GetMethod("SignalTick",
                    BindingFlags.Static | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (method == null) throw new MissingMethodException("EditorApplication.SignalTick");
                cached = (Action)Delegate.CreateDelegate(typeof(Action), method);
                _signalTick = cached;
                return cached;
            }
            catch (Exception ex)
            {
                error = ex;
                return null;
            }
        }

        static void LogFailure(Exception ex)
        {
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                AgentLogger.Warning(LogTag.MCP,
                    $"[BridgeClient] background editor wakeup unavailable; using normal editor updates: {ex.Message}");
        }
    }
}
