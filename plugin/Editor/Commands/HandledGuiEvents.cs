using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Adanub.UnityMcp.Editor.MacOS;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// The IMGUI events Unity hands to its windows while one gesture runs, read from two internal
    /// hooks of <c>GUIUtility.ProcessEvent</c>: <c>beforeEventProcessed</c>, which Unity calls before
    /// a window handles an event, and a delegate appended last to <c>processEvent</c>, which Unity
    /// calls after every other handler of it. The editor's updates are counted as well, because a
    /// modal dialog's loop stops them until the dialog closes. AppKit dispatching a posted event
    /// does not show that Unity handled it, because Unity can hand it to a window a few milliseconds
    /// later. Created on a request thread, hooked and unhooked on the main thread; a request thread
    /// waits on it.
    /// </summary>
    internal sealed class HandledGuiEvents
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        // Unity's DragAndDrop.PrepareStartDrag, which every drag in the editor calls before
        // StartDrag, clears all generic data, so this key's value surviving the handling of a
        // mouse drag means no drag was prepared.
        private const string NoDragPreparedKey = "Adanub.UnityMcp.NoDragPrepared";

        private readonly object _gate = new();
        private readonly Stack<EventType> _beingHandled = new();
        private readonly List<EventType> _handled = new();
        private readonly List<EventType> _begun = new();
        private FieldInfo _beforeEventProcessedField;
        private FieldInfo _processEventField;
        private Action<EventType, KeyCode, EventModifiers> _beforeEventProcessedHandler;
        private Func<int, IntPtr, bool> _afterProcessEventHandler;
        private EditorApplication.CallbackFunction _updateHandler;
        private Action _dialogOpenedHandler;
        private bool _hooked;
        private long _updatesRun;
        private bool _dialogOpened;

        public bool DragPreparedByLastMouseDrag { get; private set; }

        /// <summary>Hooks Unity's event processing, on the main thread.</summary>
        public string HookOrRefusal()
        {
            var guiUtility = typeof(GUIUtility);
            _beforeEventProcessedField = guiUtility.GetField("beforeEventProcessed", AnyStatic);
            _processEventField = guiUtility.GetField("processEvent", AnyStatic);
            if (_beforeEventProcessedField is null || _processEventField is null)
                return "UnityEngine.GUIUtility has no 'beforeEventProcessed' or 'processEvent' in this Unity version; update HandledGuiEvents.cs.";
            _beforeEventProcessedHandler = OnBeforeEvent;
            _afterProcessEventHandler = OnAfterEvent;
            _updateHandler = OnUpdate;
            _dialogOpenedHandler = OnDialogOpened;
            _beforeEventProcessedField.SetValue(null, Delegate.Combine((Delegate)_beforeEventProcessedField.GetValue(null), _beforeEventProcessedHandler));
            _processEventField.SetValue(null, Delegate.Combine((Delegate)_processEventField.GetValue(null), _afterProcessEventHandler));
            EditorApplication.update += _updateHandler;
            DialogEventLog.DialogOpened += _dialogOpenedHandler;
            _hooked = true;
            return null;
        }

        /// <summary>Unhooks it, on the main thread; does nothing when it is not hooked, so it is safe to run twice.</summary>
        public void Unhook()
        {
            if (!_hooked) return;
            _hooked = false;
            _beforeEventProcessedField.SetValue(null, Delegate.Remove((Delegate)_beforeEventProcessedField.GetValue(null), _beforeEventProcessedHandler));
            _processEventField.SetValue(null, Delegate.Remove((Delegate)_processEventField.GetValue(null), _afterProcessEventHandler));
            EditorApplication.update -= _updateHandler;
            DialogEventLog.DialogOpened -= _dialogOpenedHandler;
            if (DragAndDrop.GetGenericData(NoDragPreparedKey) is not null) DragAndDrop.SetGenericData(NoDragPreparedKey, null);
        }

        public enum Outcome
        {
            Met,
            DialogOpened,
            TimedOut,
        }

        /// <summary>
        /// Waits on a request thread until <paramref name="condition"/>, given this watch's state
        /// under its lock, holds, or a modal dialog opens. <paramref name="timeoutMs"/> bounds an
        /// editor that never hands the event to a window.
        /// </summary>
        public Outcome WaitUntil(Func<HandledGuiEvents, bool> condition, int timeoutMs)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            lock (_gate)
            {
                while (true)
                {
                    if (condition(this)) return Outcome.Met;
                    if (_dialogOpened) return Outcome.DialogOpened;
                    var remaining = timeoutMs - waited.ElapsedMilliseconds;
                    if (remaining <= 0) return Outcome.TimedOut;
                    Monitor.Wait(_gate, (int)remaining);
                }
            }
        }

        /// <summary>
        /// Waits until an editor update has run after this call. An event whose handling opens a modal
        /// dialog opens it inside that handling, and the dialog's loop takes the marker posted after the
        /// event at once, while the dialog is recorded only once its opening animation ends; the
        /// dialog's loop holds every editor update back until it closes, so an update after the marker
        /// shows the handling ended with no dialog open.
        /// </summary>
        public Outcome WaitForAnUpdate(int timeoutMs)
        {
            var updatesAtCall = UpdatesRun;
            return WaitUntil(seen => seen.UpdatesRun > updatesAtCall, timeoutMs);
        }

        /// <summary>Call before posting, so the next wait reads only the events handled after it.</summary>
        public void ForgetEventsSeenSoFar()
        {
            lock (_gate)
            {
                _handled.Clear();
                _begun.Clear();
            }
        }

        public bool WasHandled(EventType type)
        {
            lock (_gate) return _handled.Contains(type);
        }

        public bool HasBegun(EventType type)
        {
            lock (_gate) return _begun.Contains(type);
        }

        public long UpdatesRun
        {
            get { lock (_gate) return _updatesRun; }
        }

        private void OnBeforeEvent(EventType type, KeyCode keyCode, EventModifiers modifiers)
        {
            lock (_gate)
            {
                _beingHandled.Push(type);
                _begun.Add(type);
                Monitor.PulseAll(_gate);
            }
        }

        private bool OnAfterEvent(int viewInstanceId, IntPtr nativeEvent)
        {
            try
            {
                lock (_gate)
                {
                    if (_beingHandled.Count == 0) return false;
                    RecordAsHandled(_beingHandled.Pop());
                    Monitor.PulseAll(_gate);
                }
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Adanub MCP] Reading a handled GUI event failed: {exception}");
            }
            return false;
        }

        private void RecordAsHandled(EventType type)
        {
            if (type == EventType.MouseDown) DragAndDrop.SetGenericData(NoDragPreparedKey, true);
            if (type == EventType.MouseDrag) DragPreparedByLastMouseDrag = DragAndDrop.GetGenericData(NoDragPreparedKey) is null;
            _handled.Add(type);
        }

        // A window that leaves its handling through an exception (GUIUtility.ExitGUI throws one) stops
        // ProcessEvent before its last delegate, so OnAfterEvent never runs for that event. An update
        // runs only once the handling has returned, so every event still open then has ended.
        private void OnUpdate()
        {
            lock (_gate)
            {
                _updatesRun++;
                while (_beingHandled.Count > 0) RecordAsHandled(_beingHandled.Pop());
                Monitor.PulseAll(_gate);
            }
        }

        private void OnDialogOpened()
        {
            lock (_gate)
            {
                _dialogOpened = true;
                Monitor.PulseAll(_gate);
            }
        }
    }
}
