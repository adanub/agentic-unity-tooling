using System;
using System.Threading;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Lets one gesture, dialog press or row reveal run in the editor at a time, and refuses the
    /// others: their posted events would interleave in the editor's one queue, a reveal would scroll
    /// the rows a drag aims at, and one gesture's cleanup clears the drag marker another reads
    /// (<see cref="HandledGuiEvents"/>). Holds no Unity state, so its static constructor is safe on
    /// a request thread.
    /// </summary>
    internal static class OneGestureAtATime
    {
        private static readonly SemaphoreSlim s_gestureSlot = new(1, 1);

        public static object Run(Func<object> route)
        {
            if (!s_gestureSlot.Wait(0))
                return new { error = "Another gesture, dialog press or row reveal is running in this editor. Send this once it has answered." };
            try
            {
                return route();
            }
            finally
            {
                s_gestureSlot.Release();
            }
        }
    }
}
