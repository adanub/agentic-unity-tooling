using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Adanub.UnityMcp.Editor.Snapshot;
using Newtonsoft.Json.Linq;
using Unity.Profiling.Memory;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Profiler = UnityEngine.Profiling.Profiler;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Memory snapshot capture of this editor. memory/snapshot starts a capture and returns its path at
    /// once; memory/snapshot-status (<see cref="MemorySnapshotStatusRoute"/>) reports when the file at
    /// that path is a finished capture. The file is the only durable record — there is no job state —
    /// so a capture started before a domain reload still reports finished after it.
    /// </summary>
    public static class MemorySnapshotCommands
    {
        // The Memory Profiler package's own default folder, under the project root, so its window lists
        // what this captures.
        private const string DefaultFolder = "MemoryCaptures";

        // Native objects and allocations: every chapter memory/snapshot-diff reads, in about 45 MB for an editor,
        // where the Memory Profiler window's default set (adding the managed heap and allocation stack traces)
        // runs to about 1.5 GB.
        private const CaptureFlags DefaultFlags = CaptureFlags.NativeObjects | CaptureFlags.NativeAllocations;

        // Collection passes before an editor capture; see CollectGarbage.
        private const int MaxCollectionPasses = 6;

        [McpRoute("memory/snapshot",
            "Start a memory snapshot of this editor and return its path; memory/snapshot-status with waitMs then answers once it is " +
            "finished. Args: name (file name without extension; default <product>_<timestamp>; a name whose file exists or is being " +
            "captured returns that capture instead of starting another, so a retried call is harmless), folder (absolute or " +
            "project-relative, default MemoryCaptures - the Memory Profiler package's folder), flags (CaptureFlags names, default " +
            "NativeObjects, NativeAllocations - everything memory/snapshot-diff reads, about 45 MB for an editor; add ManagedObjects, " +
            "NativeAllocationSites, NativeStackTraces for the Memory Profiler window's full set), " +
            "collectGarbage (default true: collect managed garbage first, as the Memory Profiler window does for an editor capture).")]
        public static object Start(JObject args)
        {
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;

            string folderArg = args.Value<string>("folder");
            string folder = Path.GetFullPath(string.IsNullOrEmpty(folderArg)
                ? Path.Combine(projectRoot, DefaultFolder)
                : Path.IsPathRooted(folderArg) ? folderArg : Path.Combine(projectRoot, folderArg));

            string name = args.Value<string>("name");
            if (string.IsNullOrEmpty(name))
                name = $"{FileSafe(Application.productName)}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
            else if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return new { error = $"name '{name}' contains a character a file name cannot hold." };
            string path = Path.Combine(folder, name + SnapshotFile.Extension);

            CaptureFlags flags = DefaultFlags;
            if (args["flags"] is JArray flagNames)
            {
                flags = 0;
                foreach (var token in flagNames)
                {
                    if (!Enum.TryParse((string)token, true, out CaptureFlags flag))
                        return new { error = $"unknown capture flag '{token}'. Known: {string.Join(", ", Enum.GetNames(typeof(CaptureFlags)))}." };
                    flags |= flag;
                }
            }

            // Never a second capture onto one path: a retried call must not start another.
            if (MemorySnapshotStatusRoute.IsInFlight(path) || File.Exists(path))
                return Started(path, flags, false);

            // TakeSnapshot deletes an empty directory at its path and writes the capture in its place
            // (measured), so a path a directory holds is never handed to it.
            if (Directory.Exists(path))
                return new { error = $"a directory occupies {path}; choose another name or folder.", path };

            // Unity takes no snapshot while it compiles, and then never calls the finish callback.
            if (EditorApplication.isCompiling)
                return new { error = "Unity takes no memory snapshot while it compiles scripts. Send this again once the compile has ended.", path };

            Directory.CreateDirectory(folder);
            MemorySnapshotStatusRoute.Begin(path);
            try
            {
                if (args.Value<bool?>("collectGarbage") ?? true)
                    CollectGarbage();
                MemoryProfiler.TakeSnapshot(path, (reported, success) => MemorySnapshotStatusRoute.Finish(path, success, reported), flags);
            }
            catch (Exception ex)
            {
                MemorySnapshotStatusRoute.Finish(path, false, null);
                return new { error = $"TakeSnapshot refused the capture: {ex.GetBaseException().Message}", path };
            }
            return Started(path, flags, true);
        }

        private static Dictionary<string, object> Started(string path, CaptureFlags flags, bool started) => new Dictionary<string, object>
        {
            { "path", path },
            { "started", started },
            { "note", started ? "Capture started; memory/snapshot-status with this path says when it is finished." : "A capture of this path already exists or is running; nothing was started." },
            { "flags", flags.ToString() },
            // Recorded beside every capture: an unfocused editor may tick less often.
            { "editorApplicationActive", InternalEditorUtility.isApplicationActive },
        };

        // Several passes with a finaliser wait between them: an object whose finaliser is pending
        // survives the pass that finds it and can keep others alive into the capture. Stops early once
        // the managed heap has shrunk.
        private static void CollectGarbage()
        {
            long before = Profiler.GetMonoHeapSizeLong();
            for (int pass = 0; pass < MaxCollectionPasses; pass++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (Profiler.GetMonoHeapSizeLong() < before)
                    break;
            }
        }

        private static string FileSafe(string text)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }
    }

    /// <summary>
    /// memory/snapshot-status, which waits for a capture this domain started to call back. It reads only the file and this domain's record of the
    /// capture's finish callback, so it answers across a domain reload and never waits on the editor.
    /// Runs on the request thread, so this type holds no state whose initialiser touches Unity.
    /// </summary>
    public static class MemorySnapshotStatusRoute
    {
        private sealed class CaptureRecord
        {
            public bool Finished;
            public bool Success;
            public string ReportedPath;
        }

        // Captures this domain started, by full path. A domain reload empties it; the file alone
        // answers from then on.
        private static readonly Dictionary<string, CaptureRecord> _captures = new Dictionary<string, CaptureRecord>(StringComparer.OrdinalIgnoreCase);

        internal static void Begin(string path)
        {
            lock (_captures)
                _captures[Path.GetFullPath(path)] = new CaptureRecord();
        }

        internal static void Finish(string path, bool success, string reportedPath)
        {
            lock (_captures)
            {
                if (!_captures.TryGetValue(Path.GetFullPath(path), out var record))
                    return;
                record.Finished = true;
                record.Success = success;
                record.ReportedPath = reportedPath;
                Monitor.PulseAll(_captures);
            }
        }

        internal static bool IsInFlight(string path)
        {
            lock (_captures)
                return _captures.TryGetValue(Path.GetFullPath(path), out var record) && !record.Finished;
        }

        [McpRoute("memory/snapshot-status",
            "Whether the snapshot at a path is a finished capture. Args: path (required, from memory/snapshot), waitMs (0-1800000: " +
            "answer once a capture running in this domain has called back; the time only bounds one that never does). Reads only the file, so it answers across a domain reload. state: missing | incomplete | " +
            "complete | invalid; finished is true once the file is complete, or once the capture failed (an invalid file, or the capture's " +
            "own callback reporting failure while its domain lives).",
            RunOnRequestThread = true)]
        public static object Status(JObject args)
        {
            string path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return new { error = "path is required (memory/snapshot returns it)." };
            path = Path.GetFullPath(path);
            int waitMs = Math.Clamp(args.Value<int?>("waitMs") ?? 0, 0, McpBridgeServer.LongestWaitMs);

            bool known;
            bool? callback = null;
            string reportedPath = null;
            lock (_captures)
            {
                known = _captures.TryGetValue(path, out var record);
                var waited = Stopwatch.StartNew();
                while (known && !record.Finished && waitMs > waited.ElapsedMilliseconds)
                    Monitor.Wait(_captures, (int)(waitMs - waited.ElapsedMilliseconds));
                if (known && record.Finished)
                {
                    callback = record.Success;
                    reportedPath = record.ReportedPath;
                }
            }

            var check = SnapshotFile.Check(path);
            var complete = check.State == SnapshotFileState.Complete;
            var failed = check.State == SnapshotFileState.Invalid || callback == false;
            return new Dictionary<string, object>
            {
                { "path", path },
                { "state", check.State.ToString().ToLowerInvariant() },
                { "finished", complete || failed },
                { "failed", failed },
                { "sizeBytes", check.Length },
                { "detail", check.Detail },
                {
                    "callback",
                    callback is null
                        ? known ? "pending" : "not started in this domain (a reload since, or another caller): the file alone answers"
                        : $"{(callback == true ? "succeeded" : "failed")} ({(string.IsNullOrEmpty(reportedPath) ? "no path reported" : reportedPath)})"
                },
            };
        }
    }

    /// <summary>
    /// memory/snapshot-diff. Reading and comparing touch no Unity API, so it runs on the request thread and
    /// a large pair never holds up the editor; this type holds no state whose initialiser touches Unity.
    /// </summary>
    public static class MemorySnapshotDiffRoute
    {
        [McpRoute("memory/snapshot-diff",
            "Compare two finished snapshots of this process. Args: before, after (paths from memory/snapshot, absolute or " +
            "project-relative), limit (rows per table, default 20, max 500). Reports totals; native objects by type, with the new ones " +
            "named; native allocations and GPU resources by owning root ('area: object', or (unrooted)), with the new GPU resources " +
            "listed; allocators by used size. Each table lists only what changed, largest change first, and says how many changed in " +
            "all. Owners match by name; native objects and GPU resources by their IDs.",
            RunOnRequestThread = true)]
        public static object Diff(JObject args)
        {
            string before = args.Value<string>("before");
            string after = args.Value<string>("after");
            if (string.IsNullOrEmpty(before) || string.IsNullOrEmpty(after))
                return new { error = "before and after are required (paths from memory/snapshot)." };
            int limit = Math.Clamp(args.Value<int?>("limit") ?? 20, 1, 500);
            try
            {
                return SnapshotDiff.Compare(SnapshotDiff.Read(Path.GetFullPath(before)), SnapshotDiff.Read(Path.GetFullPath(after)), limit);
            }
            catch (SnapshotFormatException ex)
            {
                return new { error = ex.Message };
            }
        }
    }
}
