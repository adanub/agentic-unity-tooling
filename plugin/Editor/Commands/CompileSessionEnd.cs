using System.Diagnostics;
using System.Threading;
using Adanub.UnityMcp.Editor.MacOS;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Whether the compile session <see cref="ConsoleCommands"/> runs has ended, held apart from it so
    /// that a request thread can wait here without running that type's static constructor. Holds no
    /// Unity state.
    /// </summary>
    internal static class CompileSessionEnd
    {
        private static readonly object s_gate = new();
        private static bool s_ended;

        internal static void Set(bool ended)
        {
            lock (s_gate)
            {
                s_ended = ended;
                Monitor.PulseAll(s_gate);
            }
        }

        /// <summary>
        /// Blocks a request thread until the session has ended or a modal dialog holds the editor;
        /// <paramref name="timeoutMs"/> bounds a compile that never ends.
        /// </summary>
        internal static void WaitUntilEndedOrDialogOpen(int timeoutMs)
        {
            var waited = Stopwatch.StartNew();
            DialogEventLog.DialogOpened += WakeWaiters;
            try
            {
                lock (s_gate)
                {
                    while (!s_ended && !DialogEventLog.AnyDialogOpen)
                    {
                        var remaining = timeoutMs - waited.ElapsedMilliseconds;
                        if (remaining <= 0) return;
                        Monitor.Wait(s_gate, (int)remaining);
                    }
                }
            }
            finally
            {
                DialogEventLog.DialogOpened -= WakeWaiters;
            }
        }

        private static void WakeWaiters()
        {
            lock (s_gate) Monitor.PulseAll(s_gate);
        }
    }
}
