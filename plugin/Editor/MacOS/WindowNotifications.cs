using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.MacOS
{
    /// <summary>
    /// AppKit's window notifications, which AppKit posts on the main thread to the process's local
    /// notification centre: they write <see cref="DialogEventLog"/>, and a request thread waits on a
    /// window's closing. Set up on the main thread by the static constructor, which
    /// <see cref="McpBridgeServer"/> runs before it starts listening, and removed before every
    /// assembly reload, after which the callbacks would point at delegates of the unloaded domain.
    /// </summary>
    internal static class WindowNotifications
    {
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const uint Utf8 = 0x08000100;
        private const long DeliverImmediately = 4;

        // Neither name is in AppKit's public headers. The opening's is sent whether or not the editor
        // is the active application, where NSWindowDidBecomeKeyNotification is not: a dialog opening
        // in a background editor never becomes the key window. It is sent once the opening animation
        // ends, and before the closing's even when the dialog closes during that animation.
        private const string OrderedOnScreen = "NSWindowDidOrderOnScreenAndFinishAnimatingNotification";
        private const string OrderedOffScreen = "NSWindowDidOrderOffScreenNotification";

        private delegate void NotificationCallback(IntPtr center, IntPtr observer, IntPtr name, IntPtr postedObject, IntPtr userInfo);

        [DllImport(CoreFoundation)] private static extern IntPtr CFNotificationCenterGetLocalCenter();
        [DllImport(CoreFoundation)] private static extern void CFNotificationCenterAddObserver(IntPtr center, IntPtr observer, IntPtr callback, IntPtr name, IntPtr postedObject, long suspensionBehaviour);
        [DllImport(CoreFoundation)] private static extern void CFNotificationCenterRemoveEveryObserver(IntPtr center, IntPtr observer);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr instance);

        private static readonly IntPtr ObserverToken = new(0x4D435057);
        private static readonly NotificationCallback OnScreenCallback = OnWindowOrderedOnScreen;
        private static readonly NotificationCallback OffScreenCallback = OnWindowOrderedOffScreen;
        private static readonly object Gate = new();
        private static readonly Dictionary<long, ManualResetEventSlim> s_offScreenWaiters = new();
        private static bool s_observing;

        static WindowNotifications()
        {
            if (!ObjectiveC.IsSupported) return;
            Observe(OrderedOnScreen, OnScreenCallback);
            Observe(OrderedOffScreen, OffScreenCallback);
            s_observing = true;
            AssemblyReloadEvents.beforeAssemblyReload += StopObserving;
            EditorApplication.quitting += StopObserving;
        }

        private static void Observe(string notificationName, NotificationCallback callback)
        {
            var name = CFStringCreateWithCString(IntPtr.Zero, notificationName, Utf8);
            CFNotificationCenterAddObserver(CFNotificationCenterGetLocalCenter(), ObserverToken,
                Marshal.GetFunctionPointerForDelegate(callback), name, IntPtr.Zero, DeliverImmediately);
            CFRelease(name);
        }

        private static void StopObserving()
        {
            lock (Gate)
            {
                if (!s_observing) return;
                CFNotificationCenterRemoveEveryObserver(CFNotificationCenterGetLocalCenter(), ObserverToken);
                s_observing = false;
            }
        }

        // Both callbacks catch everything: AppKit's native frames are below them, and Mono leaves
        // a managed exception unwinding through native frames undefined.
        private static void OnWindowOrderedOnScreen(IntPtr center, IntPtr observer, IntPtr name, IntPtr postedObject, IntPtr userInfo)
        {
            try
            {
                if (postedObject == IntPtr.Zero || !ObjectiveC.IsKindOf(postedObject, "NSWindow") || !ModalDialogs.IsDialog(postedObject)) return;
                DialogEventLog.RecordOpening(ModalDialogs.Read(postedObject));
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Adanub MCP] Recording a dialog's opening failed: {exception}");
            }
        }

        private static void OnWindowOrderedOffScreen(IntPtr center, IntPtr observer, IntPtr name, IntPtr postedObject, IntPtr userInfo)
        {
            try
            {
                if (postedObject == IntPtr.Zero || !ObjectiveC.IsKindOf(postedObject, "NSWindow")) return;
                var windowNumber = ObjectiveC.Long(postedObject, "windowNumber");
                DialogEventLog.RecordClosingIfOpen(windowNumber);
                lock (Gate)
                {
                    if (s_offScreenWaiters.TryGetValue(windowNumber, out var waiter)) waiter.Set();
                }
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Adanub MCP] Recording a window's closing failed: {exception}");
            }
        }

        /// <summary>
        /// Starts listening for the window numbered <paramref name="windowNumber"/> leaving the
        /// screen, before the action that may close it, so a closing that follows at once is not
        /// missed. Dispose the result once done waiting.
        /// </summary>
        public static OffScreenWait ExpectOffScreen(long windowNumber)
        {
            var waiter = new ManualResetEventSlim(false);
            lock (Gate) s_offScreenWaiters[windowNumber] = waiter;
            return new OffScreenWait(windowNumber, waiter);
        }

        internal sealed class OffScreenWait : IDisposable
        {
            private readonly long _windowNumber;
            private readonly ManualResetEventSlim _waiter;

            public OffScreenWait(long windowNumber, ManualResetEventSlim waiter)
            {
                _windowNumber = windowNumber;
                _waiter = waiter;
            }

            /// <summary>Whether the window left the screen within <paramref name="timeoutMs"/>, which bounds a window that never closes.</summary>
            public bool Wait(int timeoutMs) => _waiter.Wait(timeoutMs);

            public void Dispose()
            {
                lock (Gate)
                {
                    if (s_offScreenWaiters.TryGetValue(_windowNumber, out var current) && current == _waiter)
                        s_offScreenWaiters.Remove(_windowNumber);
                }
            }
        }
    }
}
