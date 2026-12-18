using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.MacOS
{
    internal static class DialogEventKinds
    {
        public const string Opened = "opened";
        public const string Closed = "closed";
    }

    internal sealed class DialogEvent
    {
        public long Sequence;
        public string Time;
        public string Kind;
        public long DialogId;
        public DescribedDialog Dialog;
        public bool ClosedSince;
    }

    /// <summary>
    /// The record of every modal dialog opening and closing in this editor process, numbered in
    /// order, which a route that changes the editor lists from the number it started at. Written on
    /// the main thread by <see cref="WindowNotifications"/>, read from any thread under its lock.
    /// Kept in <see cref="SessionState"/> across a domain reload, during which nothing observes
    /// AppKit: when it loads again it records the openings and closings the reload hid, by
    /// comparing the dialogs open then with the ones it holds as open. A dialog that opened and
    /// closed within the reload is not recorded. <see cref="McpBridgeServer"/> runs the static
    /// constructor on the main thread before it starts listening, because it reads AppKit.
    /// </summary>
    internal static class DialogEventLog
    {
        private const int MostEventsKept = 1000;
        private const string SessionStateKey = "Adanub.UnityMcp.DialogEventLog";
        private const string NotSupported = "Dialogs are seen on macOS only.";

        private sealed class SavedLog
        {
            public long LastSequence;
            public List<DialogEvent> Events;
            public Dictionary<long, DescribedDialog> OpenDialogs;
        }

        private static readonly object Gate = new();
        private static readonly List<DialogEvent> s_events = new();
        private static readonly Dictionary<long, DescribedDialog> s_openDialogs = new();
        private static long s_lastSequence;

        static DialogEventLog()
        {
            if (!ObjectiveC.IsSupported) return;
            Restore();
            RecordWhatTheReloadHid();
            AssemblyReloadEvents.beforeAssemblyReload += Save;
        }

        public static long LastSequence
        {
            get { lock (Gate) return s_lastSequence; }
        }

        public static bool AnyDialogOpen
        {
            get { lock (Gate) return s_openDialogs.Count > 0; }
        }

        /// <summary>
        /// Raised after an opening is recorded, on the main thread, which the dialog then holds.
        /// </summary>
        public static event Action DialogOpened;

        public static void RecordOpening(ModalDialog dialog)
        {
            lock (Gate)
            {
                if (s_openDialogs.ContainsKey(dialog.WindowNumber)) return;
                var described = dialog.Describe();
                s_openDialogs[dialog.WindowNumber] = described;
                Append(DialogEventKinds.Opened, dialog.WindowNumber, described);
            }
            DialogOpened?.Invoke();
        }

        public static void RecordClosingIfOpen(long windowNumber)
        {
            lock (Gate)
            {
                if (!s_openDialogs.Remove(windowNumber, out var described)) return;
                for (var index = s_events.Count - 1; index >= 0; index--)
                {
                    if (s_events[index].DialogId != windowNumber || s_events[index].Kind != DialogEventKinds.Opened) continue;
                    s_events[index].ClosedSince = true;
                    break;
                }
                Append(DialogEventKinds.Closed, windowNumber, described);
            }
        }

        /// <summary>
        /// The events after <paramref name="afterSequence"/>, each opening with whether its dialog
        /// is still open, in the form a route's answer carries them.
        /// </summary>
        public static object ReadAfter(long afterSequence)
        {
            if (!ObjectiveC.IsSupported)
                return new { afterSequence, events = (object)null, notReadBecause = NotSupported };
            lock (Gate)
            {
                var listed = new List<object>();
                for (var index = 0; index < s_events.Count; index++)
                {
                    var dialogEvent = s_events[index];
                    if (dialogEvent.Sequence <= afterSequence) continue;
                    listed.Add(new
                    {
                        sequence = dialogEvent.Sequence,
                        time = dialogEvent.Time,
                        kind = dialogEvent.Kind,
                        stillOpen = dialogEvent.Kind == DialogEventKinds.Opened && !dialogEvent.ClosedSince,
                        dialogId = dialogEvent.DialogId,
                        dialog = dialogEvent.Dialog,
                    });
                }
                var firstKeptSequence = s_events.Count > 0 ? s_events[0].Sequence : s_lastSequence + 1;
                return new { afterSequence, events = listed, eventsDropped = afterSequence < firstKeptSequence - 1 };
            }
        }

        private static void Append(string kind, long windowNumber, DescribedDialog described)
        {
            s_events.Add(new DialogEvent
            {
                Sequence = ++s_lastSequence,
                Time = DateTimeOffset.Now.ToString("o"),
                Kind = kind,
                DialogId = windowNumber,
                Dialog = described,
            });
            if (s_events.Count > MostEventsKept) s_events.RemoveRange(0, s_events.Count - MostEventsKept);
        }

        private static void Save()
        {
            string saved;
            lock (Gate) saved = JsonConvert.SerializeObject(new SavedLog { LastSequence = s_lastSequence, Events = s_events, OpenDialogs = s_openDialogs });
            SessionState.SetString(SessionStateKey, saved);
        }

        private static void Restore()
        {
            var saved = SessionState.GetString(SessionStateKey, null);
            if (string.IsNullOrEmpty(saved)) return;
            try
            {
                var log = JsonConvert.DeserializeObject<SavedLog>(saved);
                s_lastSequence = log.LastSequence;
                if (log.Events is not null) s_events.AddRange(log.Events);
                if (log.OpenDialogs is not null)
                    foreach (var openDialog in log.OpenDialogs) s_openDialogs[openDialog.Key] = openDialog.Value;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[Adanub MCP] The dialog event log saved before the domain reload could not be read, so it starts empty: {exception.Message}");
            }
        }

        private static void RecordWhatTheReloadHid()
        {
            var open = ModalDialogs.Read();
            var openNow = new HashSet<long>();
            for (var index = 0; index < open.Count; index++) openNow.Add(open[index].WindowNumber);
            var recordedOpen = new List<long>(s_openDialogs.Keys);
            for (var index = 0; index < recordedOpen.Count; index++)
                if (!openNow.Contains(recordedOpen[index])) RecordClosingIfOpen(recordedOpen[index]);
            for (var index = 0; index < open.Count; index++) RecordOpening(open[index]);
        }
    }
}
