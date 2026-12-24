using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.MacOS
{
    internal enum PostedEventOutcome
    {
        Handled,
        DialogOpened,
        TimedOut,
    }

    /// <summary>
    /// Posts an event into the editor's own queue and waits until the editor has handled it. After
    /// the event goes a marker, an application-defined event of the bridge's own, which AppKit's
    /// local event monitor sees once the main thread takes it from the queue: one thread takes the
    /// events in order, so by then it has handled the event before it, unless that handling opened
    /// a modal dialog, whose own loop takes the marker at once. The posted event itself is
    /// not watched, because Unity takes a drag's button release inside its own drag loop, which no
    /// monitor sees. Set up on the main thread by the static constructor, which
    /// <see cref="McpBridgeServer"/> runs before it starts listening, and the monitor removed
    /// before every assembly reload, after which its handler would be a delegate of the unloaded
    /// domain.
    /// </summary>
    internal static class PostedEvents
    {
        private const short MarkerSubtype = 0x4D43;
        private const ulong MonitoredEventsMask = 1UL << (int)ObjectiveC.ApplicationDefinedEventType | 1UL << (int)ObjectiveC.FlagsChangedType;
        private const string HandlerBlockSessionKey = "Adanub.UnityMcp.PostedEvents.HandlerBlock";
        private const int BlockIsGlobal = 1 << 28;
        private const int BlockSize = 32;

        private delegate IntPtr MonitorHandler(IntPtr block, IntPtr nsEvent);

        private static readonly MonitorHandler Handler = OnMonitoredEvent;
        private static (ulong Flag, bool Down, ManualResetEventSlim Seen) s_modifierWaiter;
        private static readonly object Gate = new();
        private static readonly Dictionary<long, ManualResetEventSlim> s_markerWaiters = new();
        private static IntPtr s_monitor;
        private static long s_lastMarker;

        static PostedEvents()
        {
            if (!ObjectiveC.IsSupported) return;
            s_monitor = ObjectiveC.AddLocalMonitor(MonitoredEventsMask,HandlerBlock());
            AssemblyReloadEvents.beforeAssemblyReload += RemoveMonitor;
            EditorApplication.quitting += RemoveMonitor;
        }

        /// <summary>
        /// Posts <paramref name="nsEvent"/>, aimed at the window numbered <paramref name="windowNumber"/>,
        /// and waits until the editor has handled it, or until a modal dialog opens, which holds the
        /// main thread until it is answered. <paramref name="timeoutMs"/> bounds an editor that
        /// never takes the marker. Call from a request thread only: it blocks.
        /// </summary>
        public static PostedEventOutcome PostAndWaitUntilHandled(IntPtr nsEvent, long windowNumber, int timeoutMs)
        {
            var marker = Interlocked.Increment(ref s_lastMarker);
            var handled = new ManualResetEventSlim(false);
            // Neither event is disposed: a dialog's opening can still be raised to this handler
            // after it is removed, and a Set on a disposed event would throw there.
            var dialogOpened = new ManualResetEventSlim(false);
            Action wakeOnDialogOpened = dialogOpened.Set;
            lock (Gate) s_markerWaiters[marker] = handled;
            DialogEventLog.DialogOpened += wakeOnDialogOpened;
            try
            {
                ObjectiveC.Post(nsEvent);
                ObjectiveC.Post(ObjectiveC.ApplicationDefinedEvent(windowNumber, MarkerSubtype, marker));
                return WaitHandle.WaitAny(new[] { handled.WaitHandle, dialogOpened.WaitHandle }, timeoutMs) switch
                {
                    0 => PostedEventOutcome.Handled,
                    1 => PostedEventOutcome.DialogOpened,
                    _ => PostedEventOutcome.TimedOut,
                };
            }
            finally
            {
                DialogEventLog.DialogOpened -= wakeOnDialogOpened;
                lock (Gate) s_markerWaiters.Remove(marker);
            }
        }

        /// <summary>
        /// Presses or releases a modifier key for the login session and waits until AppKit hands the
        /// editor the change, by when the session's keyboard state holds it, or until a modal dialog
        /// opens. <paramref name="timeoutMs"/> bounds an editor that stopped being the active
        /// application, which receives no key. Call from a request thread only: it blocks.
        /// </summary>
        public static PostedEventOutcome PostModifierAndWaitUntilSeen(ModifierKey key, bool down, ulong flagsAfter, int timeoutMs)
        {
            var seen = new ManualResetEventSlim(false);
            var dialogOpened = new ManualResetEventSlim(false);
            Action wakeOnDialogOpened = dialogOpened.Set;
            lock (Gate) s_modifierWaiter = (ModifierFlags.Of(key), down, seen);
            DialogEventLog.DialogOpened += wakeOnDialogOpened;
            try
            {
                ObjectiveC.PostModifierKeyToSession((ushort)key, down, flagsAfter);
                return WaitHandle.WaitAny(new[] { seen.WaitHandle, dialogOpened.WaitHandle }, timeoutMs) switch
                {
                    0 => PostedEventOutcome.Handled,
                    1 => PostedEventOutcome.DialogOpened,
                    _ => PostedEventOutcome.TimedOut,
                };
            }
            finally
            {
                DialogEventLog.DialogOpened -= wakeOnDialogOpened;
                lock (Gate) s_modifierWaiter = default;
            }
        }

        // The handler catches everything: AppKit's native frames are below it, and Mono leaves a
        // managed exception unwinding through native frames undefined. A marker is dropped, so
        // nothing in the editor sees it; every other event goes on.
        private static IntPtr OnMonitoredEvent(IntPtr block, IntPtr nsEvent)
        {
            try
            {
                if ((ulong)ObjectiveC.Long(nsEvent, "type") == ObjectiveC.FlagsChangedType)
                {
                    var flags = (ulong)ObjectiveC.Long(nsEvent, "modifierFlags");
                    lock (Gate)
                        if (s_modifierWaiter.Seen is not null && (flags & s_modifierWaiter.Flag) != 0 == s_modifierWaiter.Down)
                            s_modifierWaiter.Seen.Set();
                    return nsEvent;
                }
                // NSEventSubtype is a short, and the register's upper bits are not defined.
                if ((short)ObjectiveC.Long(nsEvent, "subtype") != MarkerSubtype) return nsEvent;
                var marker = ObjectiveC.Long(nsEvent, "data1");
                lock (Gate) s_markerWaiters.GetValueOrDefault(marker)?.Set();
                return IntPtr.Zero;
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Adanub MCP] Reading a posted event's marker failed: {exception}");
                return nsEvent;
            }
        }

        private static void RemoveMonitor()
        {
            if (s_monitor == IntPtr.Zero) return;
            ObjectiveC.RemoveLocalMonitor(s_monitor);
            s_monitor = IntPtr.Zero;
        }

        // A global Objective-C block (Block_copy returns it unchanged): isa, flags, reserved, invoke
        // and descriptor, the descriptor holding a reserved word and the block's size. AppKit's
        // removed monitor can still hold it, so it is never freed; it is made once per editor
        // process and kept across domain reloads, each of which points it at the new handler.
        private static IntPtr HandlerBlock()
        {
            var block = (IntPtr)long.Parse(SessionState.GetString(HandlerBlockSessionKey, "0"));
            if (block == IntPtr.Zero)
            {
                var descriptor = Marshal.AllocHGlobal(16);
                Marshal.WriteInt64(descriptor, 0, 0);
                Marshal.WriteInt64(descriptor, 8, BlockSize);
                block = Marshal.AllocHGlobal(BlockSize);
                Marshal.WriteIntPtr(block, 0, GlobalBlockClass());
                Marshal.WriteInt32(block, 8, BlockIsGlobal);
                Marshal.WriteInt32(block, 12, 0);
                Marshal.WriteIntPtr(block, 24, descriptor);
                SessionState.SetString(HandlerBlockSessionKey, ((long)block).ToString());
            }
            Marshal.WriteIntPtr(block, 16, Marshal.GetFunctionPointerForDelegate(Handler));
            return block;
        }

        private const string LibSystemPath = "/usr/lib/libSystem.dylib";
        private const int DefaultSymbolSearch = -2;

        [DllImport(LibSystemPath)] private static extern IntPtr dlsym(IntPtr handle, string symbol);

        private static IntPtr GlobalBlockClass() => dlsym((IntPtr)DefaultSymbolSearch, "_NSConcreteGlobalBlock");
    }
}
