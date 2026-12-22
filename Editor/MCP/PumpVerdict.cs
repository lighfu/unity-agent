using System;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// The verdict of one PumpEditorUpdates run (#39): ADVANCING / STALLING / NOT ADVANCING.
    ///
    /// Pure and Unity-free so the Core regression harness links this file directly and pins the
    /// thresholds the tool description and its NOT ADVANCING message depend on.
    /// </summary>
    internal static class PumpVerdict
    {
        public const string Advancing = "ADVANCING";
        public const string Stalling = "STALLING";
        public const string NotAdvancing = "NOT ADVANCING";

        /// <summary>A gap between editor updates of this many seconds or more is STALLING.</summary>
        public const double StallGapSeconds = 1.0;

        /// <summary>Fewer editor updates per second than this is STALLING.</summary>
        public const double MinUpdatesPerSecond = 2.0;

        /// <summary>
        /// A window that overran the requested seconds by more than this, with at most one update, is
        /// NOT ADVANCING: the only update was the late one that ended the window.
        /// </summary>
        public const double OverrunSeconds = 2.0;

        /// <summary>Editor updates per second; 0 when no time elapsed.</summary>
        public static double Rate(int updates, double elapsedSeconds)
            => elapsedSeconds > 0 ? updates / elapsedSeconds : 0;

        /// <summary>
        /// Classifies a run. Rules in order: no update, or an overrun of more than
        /// <see cref="OverrunSeconds"/> with at most one update, is NOT ADVANCING; a longest gap of
        /// <see cref="StallGapSeconds"/> or more, or a rate under <see cref="MinUpdatesPerSecond"/>,
        /// is STALLING; anything else is ADVANCING. A negative elapsed time counts as 0.
        /// </summary>
        public static string Classify(int updates, double elapsedSeconds, int usedSeconds, double longestGapSeconds)
        {
            double elapsed = Math.Max(0, elapsedSeconds);
            double overrun = elapsed - usedSeconds;
            if (updates <= 0 || (overrun > OverrunSeconds && updates <= 1)) return NotAdvancing;
            if (longestGapSeconds >= StallGapSeconds || Rate(updates, elapsed) < MinUpdatesPerSecond) return Stalling;
            return Advancing;
        }

        /// <summary>
        /// How the requested seconds relate to the seconds actually used: equal, capped at the maximum,
        /// or raised to the 1 s minimum.
        /// </summary>
        public static string RequestText(int requested, int used)
            => requested == used ? $"requested {requested}s"
             : requested > used ? $"requested {requested}s, capped at {used}s"
             : $"requested {requested}s, raised to the {used}s minimum";
    }
}
