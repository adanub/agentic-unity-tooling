using System;
using System.Diagnostics;
using Newtonsoft.Json.Linq;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// The time a route that waits on the editor step by step may spend on its steps, given by the
    /// server's <c>waitMs</c>, which the server adds to the time it waits for the answer
    /// (<c>callBridge</c> in <c>server/src/bridge.js</c>). Each step waits for at most what is left
    /// of it; a wait outside the steps (a release after a stop, the removal of hooks) is not counted
    /// against it.
    /// </summary>
    internal sealed class CallBudget
    {
        // callBridge extends its wait by at most this much.
        private const int MostMs = 60_000;

        private readonly Stopwatch _elapsed = Stopwatch.StartNew();

        private CallBudget(int totalMs) => TotalMs = totalMs;

        public int TotalMs { get; }

        public static CallBudget From(JObject args) => new(Math.Clamp(args.Value<int?>("waitMs") ?? MostMs, 0, MostMs));

        public int RemainingMs(int stepBoundMs) => (int)Math.Clamp(TotalMs - _elapsed.ElapsedMilliseconds, 0, stepBoundMs);

        public bool IsSpent => _elapsed.ElapsedMilliseconds >= TotalMs;
    }
}
