using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor
{
    /// <summary>
    /// Local HTTP server that runs inside the Unity Editor and exposes registered MCP
    /// routes to the external Node MCP shim. Listens on 127.0.0.1 only.
    ///
    /// Requests arrive on background threads (HttpListener / ThreadPool) but Unity APIs
    /// are main-thread-only, so every route handler is marshalled onto the main thread
    /// (pumped from <see cref="EditorApplication.update"/>) and the request thread blocks
    /// until it completes, a modal dialog holds the main thread, or it times out.
    ///
    /// The server survives domain reloads (recompile, play-mode entry): it stops before a reload
    /// (beforeAssemblyReload) and the [InitializeOnLoad] static ctor restarts it on the next load.
    /// </summary>
    [InitializeOnLoad]
    public static class McpBridgeServer
    {
        // Each editor binds the first free port in this range, so multiple editors
        // (e.g. game client + game server) can run their bridges simultaneously.
        public const int PortRangeStart = 7890;
        public const int PortRangeEnd = 7899;

        private static HttpListener s_listener;
        private static Thread s_listenerThread;
        private static volatile bool s_isRunning;
        private static int s_activePort;

        private static readonly Queue<Action> s_mainThreadQueue = new();

        private const int MainThreadTimeoutMs = 30_000;

        // The longest bound a route that waits for the editor's work takes as waitMs. Every such wait is woken by
        // the work's own event, so the bound is reached only by work that never ends.
        internal const int LongestWaitMs = 1_800_000;

        // Captured on the main thread (the static ctor runs there) so RunOnMainThread can detect the
        // main thread without assuming it is managed-thread-id 1.
        private static int s_mainThreadId;

        public static bool IsRunning => s_isRunning;
        public static int ActivePort => s_isRunning ? s_activePort : 0;

        static McpBridgeServer()
        {
            // Batch-mode subprocesses (asset import workers, CLI builds) must not claim the port.
            if (Application.isBatchMode) return;

            s_mainThreadId = Thread.CurrentThread.ManagedThreadId;

            EditorApplication.update += OnEditorUpdate;
            EditorApplication.quitting += OnQuitting;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;

            // State a request-thread route reads must be built here, on the main thread, before the
            // first request can arrive: [InitializeOnLoad] order within one assembly is unspecified.
            RuntimeHelpers.RunClassConstructor(typeof(Commands.PlayModeTransitions).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(Commands.EditorIdentity).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(MainRunLoop).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(DialogEventLog).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(WindowNotifications).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(PostedEvents).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(Commands.ConsoleCommands).TypeHandle);

            // The static ctor runs on every domain load (including after a reload), so this
            // unconditionally (re)starts the bridge; beforeAssemblyReload stops it first.
            Start();
        }

        private static void Start()
        {
            if (s_isRunning) return;
            if (Application.isBatchMode) return;

            for (int port = PortRangeStart; port <= PortRangeEnd; port++)
            {
                HttpListener listener = null;
                try
                {
                    listener = new HttpListener();
                    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    listener.Start();

                    s_listener = listener;
                    s_isRunning = true;
                    s_activePort = port;

                    s_listenerThread = new Thread(ListenLoop)
                    {
                        IsBackground = true,
                        Name = "Adanub Unity MCP Bridge",
                    };
                    s_listenerThread.Start();
                    EditorRecord.WriteListening(port);

                    Debug.Log($"[Adanub MCP] Bridge started on http://127.0.0.1:{port}/  (project: {Application.productName})");
                    return;
                }
                catch (Exception ex)
                {
                    // Port busy (another editor's bridge, or an unrelated app) — try the next one.
                    try { listener?.Close(); } catch { }
                    if (port == PortRangeEnd)
                        Debug.LogError(
                            $"[Adanub MCP] Could not bind any port in {PortRangeStart}-{PortRangeEnd}: {ex.Message}. " +
                            "Close other Unity instances or free a port.");
                }
            }
        }

        private static void Stop()
        {
            if (!s_isRunning && s_listener is null) return;

            s_isRunning = false;
            try
            {
                s_listener?.Stop();
                s_listener?.Close();
                s_listenerThread?.Join(1000);
            }
            catch { /* shutting down */ }
            finally
            {
                s_listener = null;
                s_listenerThread = null;
                s_activePort = 0;
            }

            Debug.Log("[Adanub MCP] Bridge stopped");
        }

        private static void OnBeforeAssemblyReload()
        {
            if (!s_isRunning) return;
            EditorRecord.WriteReloading(s_activePort);
            Stop();
        }

        private static void OnQuitting()
        {
            EditorRecord.Delete();
            Stop();
        }

        // ─── Main-thread pump ───

        private static void OnEditorUpdate() => ProcessMainThreadQueue();

        private static void ProcessMainThreadQueue()
        {
            while (true)
            {
                Action action;
                lock (s_mainThreadQueue)
                {
                    if (s_mainThreadQueue.Count == 0) break;
                    action = s_mainThreadQueue.Dequeue();
                }

                try { action?.Invoke(); }
                catch (Exception ex) { Debug.LogError($"[Adanub MCP] Main-thread action error: {ex}"); }
            }
        }

        private sealed class QueuedWork
        {
            public const int Queued = 0;
            public const int Started = 1;
            public const int Cancelled = 2;
            public int State;
        }

        // Internal so RunOnRequestThread route handlers (which own their threading) can take
        // main-thread state snapshots between waits.
        //
        // A modal dialog runs its own event loop on the main thread, which pumps no
        // EditorApplication.update until the dialog closes, so the wait ends as soon as a dialog
        // opens, or at once when one is already open, instead of waiting out the timeout.
        internal static object RunOnMainThread(Func<object> work, int timeoutMs = MainThreadTimeoutMs)
        {
            if (Thread.CurrentThread.ManagedThreadId == s_mainThreadId)
                return work();

            var dialogOpened = new ManualResetEventSlim(false);
            Action wakeOnDialogOpened = dialogOpened.Set;
            DialogEventLog.DialogOpened += wakeOnDialogOpened;
            try
            {
                if (DialogEventLog.AnyDialogOpen)
                    return DialogHoldsMainThread(workStarted: false);

                object result = null;
                Exception error = null;
                // done is not disposed while the queued action can still run: work that a dialog or the
                // timeout left behind runs, or skips, once the main thread is free, and a Set on a
                // disposed event would throw there. dialogOpened is never disposed: a dialog's
                // opening can still be raised to its handler after the handler is removed.
                var done = new ManualResetEventSlim(false);
                var queuedWork = new QueuedWork();

                lock (s_mainThreadQueue)
                {
                    s_mainThreadQueue.Enqueue(() =>
                    {
                        if (Interlocked.CompareExchange(ref queuedWork.State, QueuedWork.Started, QueuedWork.Queued) != QueuedWork.Queued)
                            return;
                        try { result = work(); }
                        catch (Exception ex) { error = ex; }
                        finally { done.Set(); }
                    });
                }

                var woken = WaitHandle.WaitAny(new[] { done.WaitHandle, dialogOpened.WaitHandle }, timeoutMs);
                if (woken != 0)
                {
                    var workStarted = Interlocked.CompareExchange(ref queuedWork.State, QueuedWork.Cancelled, QueuedWork.Queued) == QueuedWork.Started;
                    if (woken == 1) return DialogHoldsMainThread(workStarted);
                    return new { error = $"Timed out after {timeoutMs / 1000.0:0.#} s waiting for the Unity main thread.", workStarted };
                }

                done.Dispose();
                if (error is not null)
                {
                    // GetBaseException: reflection-invoked handlers surface as TargetInvocationException,
                    // whose own message ("Exception has been thrown by...") is useless to the caller.
                    var root = error.GetBaseException();
                    return new { error = root.Message, stackTrace = root.StackTrace };
                }
                return result;
            }
            finally
            {
                DialogEventLog.DialogOpened -= wakeOnDialogOpened;
            }
        }

        /// <summary>
        /// Queues <paramref name="work"/> to run at the next editor update, without waiting for it and
        /// without a dialog cancelling it: a modal dialog holds it back until the dialog closes.
        /// </summary>
        internal static void RunAtNextUpdate(Action work)
        {
            lock (s_mainThreadQueue) s_mainThreadQueue.Enqueue(work);
        }

        private static object DialogHoldsMainThread(bool workStarted) => new
        {
            error = workStarted
                ? "A modal dialog opened while this request's work ran on the Unity editor's main thread, and holds it. " +
                  "The work goes on once the dialog is answered (unity_dialog_list, unity_dialog_press), and its result is not reported."
                : "A modal dialog holds the Unity editor's main thread, so this request's work was cancelled before it started. " +
                  "Answer the dialog (unity_dialog_list, unity_dialog_press), then send the request again.",
            dialogHoldsMainThread = true,
            workStarted,
        };

        // ─── HTTP listener ───

        private static void ListenLoop()
        {
            while (s_isRunning)
            {
                try
                {
                    var context = s_listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ => HandleRequest(context));
                }
                catch (HttpListenerException) when (!s_isRunning) { break; }
                catch (ObjectDisposedException) { break; }
                catch (ThreadAbortException) { break; }
                catch (Exception ex)
                {
                    if (s_isRunning) Debug.LogError($"[Adanub MCP] Listener error: {ex.Message}");
                }
            }
        }

        private static void HandleRequest(HttpListenerContext context)
        {
            var response = context.Response;
            try
            {
                string path = context.Request.Url.AbsolutePath.TrimStart('/');
                if (!path.StartsWith("api/"))
                {
                    SendJson(response, 404, new { error = "Not found. Routes are served under /api/." });
                    return;
                }

                string route = path.Substring("api/".Length);

                string body = "";
                if (context.Request.HasEntityBody)
                {
                    // JSON text is UTF-8 (RFC 8259), and the server sends no charset, for which ContentEncoding
                    // falls back to the system's default encoding and garbles every non-ASCII argument.
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                        body = reader.ReadToEnd();
                }

                JObject args;
                try
                {
                    args = string.IsNullOrEmpty(body) ? new JObject() : JObject.Parse(body);
                }
                catch (Exception ex)
                {
                    SendJson(response, 200, new { error = $"Invalid JSON body: {ex.Message}" });
                    return;
                }

                var dialogEventsAfterSequence = TakeDialogEventsAfterSequence(args);

                object result;
                if (McpRouteRegistry.TryGet(route, out var entry) && entry.RunOnRequestThread)
                {
                    // A handler that waits: runs on this request thread and hops to the main
                    // thread itself per snapshot, so the editor never blocks on the wait.
                    try { result = entry.Handler(args); }
                    catch (Exception ex) { result = new { error = ex.GetBaseException().Message, stackTrace = ex.GetBaseException().StackTrace }; }
                }
                else
                {
                    result = RunOnMainThread(() => Dispatch(route, args));
                }

                var answerThenRun = result as AnswerThenRun;
                if (answerThenRun is not null) result = answerThenRun.Answer;
                if (dialogEventsAfterSequence.HasValue)
                    result = new { result, dialogEvents = DialogEventLog.ReadAfter(dialogEventsAfterSequence.Value) };
                SendJson(response, 200, result);
                if (answerThenRun is not null) RunAtNextUpdate(answerThenRun.Work);
            }
            catch (Exception ex)
            {
                SendJson(response, 500, new { error = ex.Message, stackTrace = ex.StackTrace });
            }
        }

        private static object Dispatch(string route, JObject args)
        {
            if (!McpRouteRegistry.TryGet(route, out var entry))
                return new { error = $"Unknown route: {route}" };

            return entry.Handler(args);
        }

        // A request asks for the dialogs that opened or closed while its route ran with
        // `listDialogEvents: true`, listed after the last one recorded as it arrives, or with
        // `dialogEventsAfterSequence`, listed after that number: a tool that sends several requests
        // passes the number its first answer started after, so its listing covers the whole call.
        // Both are taken out of the route's arguments.
        private const string ListDialogEventsMember = "listDialogEvents";
        private const string DialogEventsAfterSequenceMember = "dialogEventsAfterSequence";

        private static long? TakeDialogEventsAfterSequence(JObject args)
        {
            var listRequested = args.Value<bool?>(ListDialogEventsMember) ?? false;
            var afterSequence = args.Value<long?>(DialogEventsAfterSequenceMember);
            args.Remove(ListDialogEventsMember);
            args.Remove(DialogEventsAfterSequenceMember);
            if (afterSequence.HasValue) return afterSequence;
            return listRequested ? DialogEventLog.LastSequence : null;
        }

        // Guard against multi-MB payloads (e.g. a full scene hierarchy) overwhelming the
        // stdio transport on the Node side. Handlers should paginate; this is the backstop.
        private const int ResponseHardLimitBytes = 12 * 1024 * 1024;

        private static void SendJson(HttpListenerResponse response, int statusCode, object data)
        {
            try
            {
                string json = JsonConvert.SerializeObject(data);
                byte[] buffer = Encoding.UTF8.GetBytes(json);

                if (buffer.Length > ResponseHardLimitBytes)
                {
                    json = JsonConvert.SerializeObject(new
                    {
                        error = "response_too_large",
                        sizeBytes = buffer.Length,
                        limitBytes = ResponseHardLimitBytes,
                        message = "Response exceeded the size limit. Use pagination args (maxNodes, maxDepth, limit, count, parentPath) to narrow it.",
                    });
                    buffer = Encoding.UTF8.GetBytes(json);
                    statusCode = 413;
                }

                response.StatusCode = statusCode;
                response.ContentType = "application/json";
                response.ContentLength64 = buffer.Length;
                response.OutputStream.Write(buffer, 0, buffer.Length);
            }
            catch (Exception ex)
            {
                // An in-flight response losing its listener to Stop() is expected during a domain
                // reload (e.g. a compile/status wait spanning a clean compile) — the client
                // sends it again after the reload, so don't pollute the console for it.
                var benignShutdown = !s_isRunning && ex is ObjectDisposedException or HttpListenerException;
                if (!benignShutdown)
                    Debug.LogError($"[Adanub MCP] Failed to send response: {ex.Message}");
            }
            finally
            {
                try { response.OutputStream.Close(); } catch { }
            }
        }
    }
}
