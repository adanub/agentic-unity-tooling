using System;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.MacOS
{
    /// <summary>
    /// Runs code on the editor's main thread from a request thread while a modal dialog holds that
    /// thread, where the bridge's own queue (pumped from <see cref="EditorApplication.update"/>) is
    /// not served: a run loop source on the main run loop in its common modes, which include the
    /// mode a modal dialog runs the loop in, performs the work when a request thread signals it.
    /// AppKit objects are read only on the main thread, so every read of one made while a dialog may
    /// hold that thread goes through here.
    /// Created on the main thread by the static constructor, which <see cref="McpBridgeServer"/>
    /// runs before it starts listening, and invalidated before every assembly reload, after which
    /// its callback would point at a delegate of the unloaded domain.
    /// </summary>
    internal static class MainRunLoop
    {
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string LibSystemPath = "/usr/lib/libSystem.dylib";

        [StructLayout(LayoutKind.Sequential)]
        private struct SourceContext
        {
            public IntPtr Version, Info, Retain, Release, CopyDescription, Equal, Hash, Schedule, Cancel, Perform;
        }

        private delegate void PerformCallback(IntPtr info);

        [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetMain();
        [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopSourceCreate(IntPtr allocator, long order, ref SourceContext context);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopSourceSignal(IntPtr source);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopSourceInvalidate(IntPtr source);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopWakeUp(IntPtr runLoop);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr instance);
        [DllImport(LibSystemPath)] private static extern IntPtr dlopen(string path, int mode);
        [DllImport(LibSystemPath)] private static extern IntPtr dlsym(IntPtr handle, string symbol);

        private sealed class PendingWork
        {
            public Func<object> Work;
            public object Result;
            public Exception Error;
            public readonly ManualResetEventSlim Done = new(false);
            public volatile bool Abandoned;
        }

        private sealed class RunLoopSourceUnavailableException : InvalidOperationException
        {
            public RunLoopSourceUnavailableException()
                : base("The main run loop source is not set up (the editor is reloading its assemblies or quitting).")
            {
            }
        }

        // One piece of work at a time: the source carries no argument, so its callback runs
        // whatever is pending, and a second request waits for the first.
        private static readonly object RequestGate = new();
        // Apart from RequestGate, which a request holds while it waits for the main thread: the
        // invalidation runs on the main thread and must never wait for that request.
        private static readonly object SourceGate = new();
        private static readonly PerformCallback Perform = OnPerform;
        private static IntPtr s_source;
        private static PendingWork s_pending;

        static MainRunLoop()
        {
            if (!ObjectiveC.IsSupported) return;
            var context = new SourceContext { Perform = Marshal.GetFunctionPointerForDelegate(Perform) };
            s_source = CFRunLoopSourceCreate(IntPtr.Zero, 0, ref context);
            var commonModes = Marshal.ReadIntPtr(dlsym(dlopen(CoreFoundation, 1), "kCFRunLoopCommonModes"));
            CFRunLoopAddSource(CFRunLoopGetMain(), s_source, commonModes);
            AssemblyReloadEvents.beforeAssemblyReload += Invalidate;
            EditorApplication.quitting += Invalidate;
        }

        private static void Invalidate()
        {
            lock (SourceGate)
            {
                if (s_source == IntPtr.Zero) return;
                CFRunLoopSourceInvalidate(s_source);
                CFRelease(s_source);
                s_source = IntPtr.Zero;
            }
        }

        private static void OnPerform(IntPtr _)
        {
            var pending = Interlocked.Exchange(ref s_pending, null);
            if (pending is null || pending.Abandoned) return;
            try { pending.Result = pending.Work(); }
            catch (Exception exception) { pending.Error = exception; }
            finally { pending.Done.Set(); }
        }

        /// <summary>
        /// Runs <paramref name="work"/> on the main thread and returns its result. Call from a
        /// request thread only: it blocks. <paramref name="timeoutMs"/> bounds a main thread that
        /// never runs its run loop (stuck in long work of its own), and is reported as an error.
        /// </summary>
        public static object Run(Func<object> work, int timeoutMs)
        {
            lock (RequestGate)
            {
                var pending = new PendingWork { Work = work };
                lock (SourceGate)
                {
                    if (s_source == IntPtr.Zero) throw new RunLoopSourceUnavailableException();
                    s_pending = pending;
                    CFRunLoopSourceSignal(s_source);
                    CFRunLoopWakeUp(CFRunLoopGetMain());
                }
                if (!pending.Done.Wait(timeoutMs))
                {
                    pending.Abandoned = true;
                    Interlocked.CompareExchange(ref s_pending, null, pending);
                    throw new TimeoutException($"The editor's main thread did not run its run loop within {timeoutMs / 1000} s: it is busy with work of its own.");
                }
                if (pending.Error is not null) throw pending.Error;
                return pending.Result;
            }
        }

        /// <summary>
        /// Runs <paramref name="cleanup"/> on the main thread now, while a dialog holds it too, or,
        /// when the main thread does not run its run loop within <paramref name="timeoutMs"/>, at the
        /// next editor update, so it is never dropped. The work can then run twice, so it must be
        /// safe to. Never throws: what the cleanup throws is logged. Call from a request thread only.
        /// </summary>
        public static void RunOrRunAtNextUpdate(Action cleanup, int timeoutMs)
        {
            try
            {
                Run(() =>
                {
                    cleanup();
                    return null;
                }, timeoutMs);
            }
            catch (Exception exception) when (exception is TimeoutException or RunLoopSourceUnavailableException)
            {
                McpBridgeServer.RunAtNextUpdate(cleanup);
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Adanub MCP] A cleanup on the editor's main thread failed: {exception}");
            }
        }
    }
}
