using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Adanub.UnityMcp.Editor.MacOS;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Waits for one of the editor's views to have drawn, and reads what that draw produced. A view is
    /// Unity's internal <c>GUIView</c>, which shows one window of a dock at a time. The read runs in a
    /// delegate appended last to the internal <c>GUIUtility.processEvent</c>, which Unity calls after
    /// every other handler of the view's repaint, or, when a handler left the repaint through an
    /// exception (<c>GUIUtility.ExitGUI</c> throws one) and Unity called none after it, at the next
    /// editor update. While the read answers null, another draw is requested.
    /// Created on a request thread, started and unhooked on the main thread; a request thread waits on it.
    /// </summary>
    internal sealed class WindowDrawWait
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const int CleanupTimeoutMs = 5_000;

        private readonly object _gate = new();
        private readonly Func<UnityEngine.Object> _viewToDraw;
        private readonly Action<UnityEngine.Object> _requestDraw;
        private readonly Func<object> _readOrNull;
        private FieldInfo _beforeEventProcessedField;
        private FieldInfo _processEventField;
        private Action<EventType, KeyCode, EventModifiers> _beforeEventProcessedHandler;
        private Func<int, IntPtr, bool> _firstProcessEventHandler;
        private Func<int, IntPtr, bool> _afterProcessEventHandler;
        private EventType _eventBeingHandled;
        private bool _drawBegun;
        private int _viewInstanceId;
        private bool _hooked;
        private object _read;
        private Exception _readError;
        private bool _dialogOpened;

        private WindowDrawWait(Func<UnityEngine.Object> viewToDraw, Action<UnityEngine.Object> requestDraw, Func<object> readOrNull)
        {
            _viewToDraw = viewToDraw;
            _requestDraw = requestDraw;
            _readOrNull = readOrNull;
        }

        /// <summary>
        /// Runs <paramref name="startOrRefusal"/> on the main thread, requests a draw of the view, and
        /// waits on this request thread until the view has drawn what is read, or a modal dialog opens.
        /// <paramref name="timeoutMs"/> bounds a view Unity never draws.
        /// </summary>
        /// <param name="startOrRefusal">What the draw is to show; a result other than null refuses, and nothing is drawn.</param>
        /// <param name="viewToDraw">The view waited for, read when the wait starts and whenever keyboard focus moves; null when there is none.</param>
        /// <param name="requestDraw">Asks for that view to be drawn.</param>
        /// <param name="readOrNull">Reads what the draw produced, or null when it is not there yet.</param>
        /// <param name="refusal">The refusal, or the error of a main thread that did not run the start.</param>
        /// <param name="read">What was read; null when there was no view to draw.</param>
        public static HandledGuiEvents.Outcome DrawAndRead(Func<object> startOrRefusal, Func<UnityEngine.Object> viewToDraw,
            Action<UnityEngine.Object> requestDraw, Func<object> readOrNull, int timeoutMs, out object refusal, out object read)
        {
            var elapsed = Stopwatch.StartNew();
            var wait = new WindowDrawWait(viewToDraw, requestDraw, readOrNull);
            read = null;
            try
            {
                refusal = McpBridgeServer.RunOnMainThread(() =>
                {
                    var refused = startOrRefusal();
                    if (refused is null) wait.Start();
                    return refused;
                }, timeoutMs);
                if (refusal is not null)
                    return DialogEventLog.AnyDialogOpen ? HandledGuiEvents.Outcome.DialogOpened : HandledGuiEvents.Outcome.TimedOut;
                return wait.Wait((int)Math.Max(0, timeoutMs - elapsed.ElapsedMilliseconds), out read);
            }
            finally
            {
                MainRunLoop.RunOrRunAtNextUpdate(wait.Unhook, CleanupTimeoutMs);
            }
        }

        /// <summary>The view that shows <paramref name="window"/>.</summary>
        public static UnityEngine.Object ViewOf(EditorWindow window) =>
            Bound(typeof(EditorWindow).GetField("m_Parent", AnyInstance), "EditorWindow.m_Parent").GetValue(window) as UnityEngine.Object;

        public static UnityEngine.Object ViewWithKeyboardFocus() =>
            Bound(ViewType.GetProperty("focusedView", AnyStatic), "GUIView.focusedView").GetValue(null) as UnityEngine.Object;

        public static void Repaint(UnityEngine.Object view) =>
            Bound(ViewType.GetMethod("Repaint", AnyInstance, null, Type.EmptyTypes, null), "GUIView.Repaint()").Invoke(view, null);

        private static Type ViewType => Bound(typeof(EditorWindow).Assembly.GetType("UnityEditor.GUIView"), "UnityEditor.GUIView");

        private static T Bound<T>(T member, string name) where T : MemberInfo =>
            member ?? throw new MissingMemberException($"There is no {name} in this Unity version; update WindowDrawWait.cs.");

        private void Start()
        {
            _processEventField = Bound(typeof(GUIUtility).GetField("processEvent", AnyStatic), "GUIUtility.processEvent");
            _beforeEventProcessedField = Bound(typeof(GUIUtility).GetField("beforeEventProcessed", AnyStatic), "GUIUtility.beforeEventProcessed");
            _beforeEventProcessedHandler = (type, _, _) => _eventBeingHandled = type;
            _firstProcessEventHandler = OnEventBegun;
            _afterProcessEventHandler = OnAfterEvent;
            _beforeEventProcessedField.SetValue(null, Delegate.Combine((Delegate)_beforeEventProcessedField.GetValue(null), _beforeEventProcessedHandler));
            _processEventField.SetValue(null, Delegate.Combine(_firstProcessEventHandler, (Delegate)_processEventField.GetValue(null), _afterProcessEventHandler));
            EditorApplication.update += OnUpdate;
            EditorWindow.windowFocusChanged += RequestDraw;
            DialogEventLog.DialogOpened += OnDialogOpened;
            _hooked = true;
            RequestDraw();
        }

        private void Unhook()
        {
            if (!_hooked) return;
            _hooked = false;
            _beforeEventProcessedField.SetValue(null, Delegate.Remove((Delegate)_beforeEventProcessedField.GetValue(null), _beforeEventProcessedHandler));
            _processEventField.SetValue(null, Delegate.Remove((Delegate)_processEventField.GetValue(null), _firstProcessEventHandler));
            _processEventField.SetValue(null, Delegate.Remove((Delegate)_processEventField.GetValue(null), _afterProcessEventHandler));
            EditorApplication.update -= OnUpdate;
            EditorWindow.windowFocusChanged -= RequestDraw;
            DialogEventLog.DialogOpened -= OnDialogOpened;
        }

        private HandledGuiEvents.Outcome Wait(int timeoutMs, out object read)
        {
            var waited = Stopwatch.StartNew();
            lock (_gate)
            {
                while (true)
                {
                    read = _read;
                    if (_readError is not null) throw _readError;
                    if (_read is not null || _viewInstanceId == 0) return HandledGuiEvents.Outcome.Met;
                    if (_dialogOpened) return HandledGuiEvents.Outcome.DialogOpened;
                    var remaining = timeoutMs - waited.ElapsedMilliseconds;
                    if (remaining <= 0) return HandledGuiEvents.Outcome.TimedOut;
                    Monitor.Wait(_gate, (int)remaining);
                }
            }
        }

        private void RequestDraw()
        {
            var view = _viewToDraw();
            lock (_gate)
            {
                _viewInstanceId = view == null ? 0 : view.GetInstanceID();
                Monitor.PulseAll(_gate);
            }
            if (view != null) _requestDraw(view);
        }

        private bool OnEventBegun(int viewInstanceId, IntPtr nativeEvent)
        {
            if (viewInstanceId == _viewInstanceId && _eventBeingHandled == EventType.Repaint) _drawBegun = true;
            return false;
        }

        private bool OnAfterEvent(int viewInstanceId, IntPtr nativeEvent)
        {
            if (viewInstanceId == _viewInstanceId) ReadIfDrawn();
            return false;
        }

        private void OnUpdate() => ReadIfDrawn();

        private void ReadIfDrawn()
        {
            if (!_drawBegun) return;
            _drawBegun = false;
            if (_read is not null || _readError is not null) return;
            object read = null;
            Exception error = null;
            try
            {
                read = _readOrNull();
                if (read is null) RequestDraw();
            }
            catch (Exception exception)
            {
                // Thrown on, it would escape into Unity's handling of the window's repaint.
                error = exception.GetBaseException();
            }
            lock (_gate)
            {
                _read = read;
                _readError = error;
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
