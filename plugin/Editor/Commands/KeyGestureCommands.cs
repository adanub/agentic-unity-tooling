using System;
using System.Collections.Generic;
using System.Diagnostics;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Key presses on the editor's focused control, posted as key events into the editor's own queue,
    /// each once the editor has handled the one before it, so the control does all a person's key
    /// press does. macOS only. No static state that touches Unity: the type's static constructor would
    /// run on a request thread.
    /// </summary>
    public static class KeyGestureCommands
    {
        private const int HandlingTimeoutMs = 30_000;
        private const int CleanupTimeoutMs = 5_000;
        private const int ReleaseAfterStopTimeoutMs = 5_000;
        private const string WindowDrawingAfterKey = "window drawing after it";

        [McpRoute("gesture/keys",
            "Presses keys on the editor's focused control, as a person does. Args: keys, a list whose entries are each " +
            "{ key, modifiers } or { text }. A key is Return, Escape, Tab, Space, Delete, ForwardDelete, Left, Right, Up, Down, " +
            "Home, End, PageUp, PageDown, F1 to F12, or a letter A to Z or digit 0 to 9, the key that types it on the current " +
            "keyboard layout; modifiers is a list of command, shift, option and control, held down around the key. A text is " +
            "typed one character at a time, each with the key, and the Shift or Option, that types it on the current layout; a " +
            "character no single key types there (one reached through a dead key, or through no key) is refused, naming it, and " +
            "nothing is posted. Each key goes down, then up, each once the editor has handled the event before it, and the next " +
            "key waits until two editor updates have run, by which the window has drawn what the key changed (a rename field " +
            "takes text only once drawn). Answers once the last key is handled, or once a modal dialog opens; keys left when the " +
            "call's time runs out are not posted. A press that stops after a key went down (a step not handled in time, or a " +
            "dialog opening) posts the ups of the key and modifiers it left down, so the editor is not left holding them: the " +
            "answer's releasedAfterStop, present only then, names them, releasesHandled says whether the editor handled them, and " +
            "postedEventsMayStillAct that events it has not handled stay queued and may still take effect. Refused when the editor is not the active application, while a modal dialog is " +
            "open, when no editor window has keyboard focus, and while another gesture, dialog press or row reveal runs. macOS only.",
            RunOnRequestThread = true)]
        public static object Keys(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = "Key presses are posted on macOS only." };
            if (args["keys"] is not JArray { Count: > 0 } keys)
                return new { error = "Give 'keys', a list of { key, modifiers } and { text } entries." };
            return OneGestureAtATime.Run(() => Run(keys, CallBudget.From(args)));
        }

        private static object Run(JArray keys, CallBudget budget)
        {
            var handledEvents = new HandledGuiEvents();
            try
            {
                var planned = McpBridgeServer.RunOnMainThread(() => Plan(keys, handledEvents), budget.RemainingMs(int.MaxValue));
                return planned is KeyPlan plan ? Post(plan, budget) : planned;
            }
            finally
            {
                MainRunLoop.RunOrRunAtNextUpdate(handledEvents.Unhook, CleanupTimeoutMs);
            }
        }

        private static object Post(KeyPlan plan, CallBudget budget)
        {
            var handledEvents = plan.HandledEvents;
            var posted = new List<string>();
            for (var index = 0; index < plan.Presses.Count; index++)
            {
                var press = plan.Presses[index];
                if (budget.IsSpent)
                {
                    var unposted = new List<string>();
                    for (var later = index; later < plan.Presses.Count; later++) unposted.Add(plan.Presses[later].Name);
                    return new
                    {
                        error = $"The call's {budget.TotalMs / 1000.0:0.#} s ran out before {press.Name} was posted.",
                        window = plan.WindowName,
                        posted,
                        notPosted = unposted,
                    };
                }
                var keysDown = new KeysDown();
                var failedEvent = PostPress(press, plan.WindowNumber, handledEvents, budget, keysDown, out var outcome);
                if (failedEvent is null)
                {
                    posted.Add(press.Name);
                    continue;
                }
                var notPosted = new List<string>();
                for (var later = index + 1; later < plan.Presses.Count; later++) notPosted.Add(plan.Presses[later].Name);

                var dialogOpened = outcome == HandledGuiEvents.Outcome.DialogOpened;
                var stopReason = dialogOpened
                    ? $"A modal dialog opened while the editor handled the {failedEvent} of {press.Name}: it is listed after this result. Answer it with unity_dialog_press."
                    : $"No window of the editor handled the {failedEvent} of {press.Name} within {HandlingTimeoutMs / 1000} s, " +
                      $"or before the call's {budget.TotalMs / 1000.0:0.#} s ran out.";
                var releasedAfterStop = ReleaseKeysLeftDown(press, keysDown, plan.WindowNumber, handledEvents, out var releasesHandled);
                releasesHandled &= !dialogOpened && !DialogEventLog.AnyDialogOpen;
                var releaseNote = releasedAfterStop.Count == 0
                    ? ""
                    : $" Released after the stop, as they were left down: {string.Join(", ", releasedAfterStop)}" +
                      (releasesHandled
                          ? ", each handled by the editor."
                          : dialogOpened || DialogEventLog.AnyDialogOpen
                              ? "; whether a window takes them is known only once the dialog is answered."
                              : $"; the editor had not handled them all within {ReleaseAfterStopTimeoutMs / 1000} s.");
                // The last up's marker follows every event posted before it on the one queue, so
                // handled ups show those were handled too.
                var postedEventsMayStillAct = releasedAfterStop.Count > 0
                    ? !releasesHandled
                    : outcome == HandledGuiEvents.Outcome.TimedOut && failedEvent != WindowDrawingAfterKey;
                var stillQueuedNote = postedEventsMayStillAct
                    ? " Events the editor has not handled stay in its queue and are handled once it is free, so the key may still " +
                      "take effect: read the editor's state before sending it again."
                    : "";
                var stoppedAnswer = new Dictionary<string, object>();
                if (!dialogOpened) stoppedAnswer["error"] = stopReason + releaseNote + stillQueuedNote;
                stoppedAnswer["window"] = plan.WindowName;
                if (dialogOpened) stoppedAnswer["handled"] = false;
                stoppedAnswer["posted"] = posted;
                stoppedAnswer["stoppedAt"] = press.Name;
                stoppedAnswer["notPosted"] = notPosted;
                if (releasedAfterStop.Count > 0)
                {
                    stoppedAnswer["releasedAfterStop"] = releasedAfterStop;
                    stoppedAnswer["releasesHandled"] = releasesHandled;
                }
                stoppedAnswer["postedEventsMayStillAct"] = postedEventsMayStillAct;
                if (dialogOpened) stoppedAnswer["note"] = stopReason + releaseNote + stillQueuedNote;
                return stoppedAnswer;
            }
            return new { window = plan.WindowName, handled = true, posted };
        }

        /// <summary>Posts one press; returns null once it is handled, or the name of the event that was not.</summary>
        private static string PostPress(KeyPress press, long windowNumber, HandledGuiEvents handledEvents, CallBudget budget, KeysDown keysDown,
            out HandledGuiEvents.Outcome outcome)
        {
            ulong flags = 0;
            for (var index = 0; index < press.Modifiers.Length; index++)
            {
                // A modifier key reaches no window as an event of its own: the key events after it carry its flag,
                // so AppKit taking it from the queue is all there is to wait for.
                flags |= ModifierFlags.Of(press.Modifiers[index]);
                keysDown.ModifierCount = index + 1;
                outcome = Outcome(PostedEvents.PostAndWaitUntilHandled(ObjectiveC.ModifierKeyEvent((ushort)press.Modifiers[index], flags), windowNumber,
                    budget.RemainingMs(HandlingTimeoutMs)));
                if (outcome != HandledGuiEvents.Outcome.Met) return $"{press.Modifiers[index]} key going down";
            }

            handledEvents.ForgetEventsSeenSoFar();
            keysDown.KeyIsDown = true;
            ObjectiveC.Post(ObjectiveC.KeyEvent(press.KeyCode, true, flags, press.Characters));
            outcome = handledEvents.WaitUntil(seen => seen.WasHandled(EventType.KeyDown), budget.RemainingMs(HandlingTimeoutMs));
            if (outcome != HandledGuiEvents.Outcome.Met) return "key going down";

            // The typed character reaches the window as a second KeyDown, which can be handled after the first
            // but always before the KeyUp.
            handledEvents.ForgetEventsSeenSoFar();
            keysDown.KeyIsDown = false;
            ObjectiveC.Post(ObjectiveC.KeyEvent(press.KeyCode, false, flags, press.Characters));
            outcome = handledEvents.WaitUntil(seen => seen.WasHandled(EventType.KeyUp), budget.RemainingMs(HandlingTimeoutMs));
            if (outcome != HandledGuiEvents.Outcome.Met) return "key going up";

            for (var index = press.Modifiers.Length - 1; index >= 0; index--)
            {
                flags &= ~ModifierFlags.Of(press.Modifiers[index]);
                keysDown.ModifierCount = index;
                outcome = Outcome(PostedEvents.PostAndWaitUntilHandled(ObjectiveC.ModifierKeyEvent((ushort)press.Modifiers[index], flags), windowNumber,
                    budget.RemainingMs(HandlingTimeoutMs)));
                if (outcome != HandledGuiEvents.Outcome.Met) return $"{press.Modifiers[index]} key going up";
            }

            // What the key changed is drawn in the editor update after the one following its handling: a rename
            // field drops text typed before it is drawn. A modal dialog's loop holds updates back until it closes.
            var updatesAtRelease = handledEvents.UpdatesRun;
            outcome = handledEvents.WaitUntil(seen => seen.UpdatesRun >= updatesAtRelease + 2, budget.RemainingMs(HandlingTimeoutMs));
            return outcome == HandledGuiEvents.Outcome.Met ? null : WindowDrawingAfterKey;
        }

        // Every up is posted, whatever the waits answer; together they wait at most ReleaseAfterStopTimeoutMs.
        private static List<string> ReleaseKeysLeftDown(KeyPress press, KeysDown keysDown, long windowNumber, HandledGuiEvents handledEvents,
            out bool allHandled)
        {
            var released = new List<string>();
            allHandled = true;
            var elapsed = Stopwatch.StartNew();
            int RemainingMs() => (int)Math.Max(0, ReleaseAfterStopTimeoutMs - elapsed.ElapsedMilliseconds);

            ulong flags = 0;
            for (var index = 0; index < keysDown.ModifierCount; index++) flags |= ModifierFlags.Of(press.Modifiers[index]);
            if (keysDown.KeyIsDown)
            {
                allHandled &= PostedEvents.PostAndWaitUntilHandled(ObjectiveC.KeyEvent(press.KeyCode, false, flags, press.Characters), windowNumber,
                    RemainingMs()) == PostedEventOutcome.Handled;
                released.Add(press.Name);
            }
            for (var index = keysDown.ModifierCount - 1; index >= 0; index--)
            {
                flags &= ~ModifierFlags.Of(press.Modifiers[index]);
                allHandled &= PostedEvents.PostAndWaitUntilHandled(ObjectiveC.ModifierKeyEvent((ushort)press.Modifiers[index], flags), windowNumber,
                    RemainingMs()) == PostedEventOutcome.Handled;
                released.Add($"{press.Modifiers[index]} key");
            }
            if (released.Count > 0 && allHandled)
                allHandled = handledEvents.WaitForAnUpdate(RemainingMs()) == HandledGuiEvents.Outcome.Met;
            return released;
        }

        private sealed class KeysDown
        {
            public int ModifierCount;
            public bool KeyIsDown;
        }

        private static HandledGuiEvents.Outcome Outcome(PostedEventOutcome outcome) => outcome switch
        {
            PostedEventOutcome.Handled => HandledGuiEvents.Outcome.Met,
            PostedEventOutcome.DialogOpened => HandledGuiEvents.Outcome.DialogOpened,
            _ => HandledGuiEvents.Outcome.TimedOut,
        };

        private static object Plan(JArray entries, HandledGuiEvents handledEvents)
        {
            if (DialogEventLog.AnyDialogOpen)
                return new { error = "A modal dialog is open, and it takes every key press. Answer it with unity_dialog_press." };
            if (!ObjectiveC.ApplicationIsActive)
                return new { error = "The editor is not the active application, and events posted to it then do nothing. Bring it to the front first." };
            var windowNumber = ObjectiveC.KeyWindowNumber;
            if (windowNumber == 0) return new { error = "No window of the editor has keyboard focus." };

            var layout = KeyboardLayout.Current(out var refusal);
            if (layout is null) return new { error = refusal };
            var presses = new List<KeyPress>();
            try
            {
                for (var index = 0; index < entries.Count; index++)
                {
                    refusal = entries[index] is JObject entry ? Read(entry, layout, presses) : "is not an object.";
                    if (refusal != null) return new { error = $"Keys entry {index}: {refusal} Nothing was posted." };
                }
            }
            finally
            {
                layout.Release();
            }

            var hookRefusal = handledEvents.HookOrRefusal();
            if (hookRefusal is not null) return new { error = hookRefusal };
            var focused = EditorWindow.focusedWindow;
            return new KeyPlan
            {
                WindowNumber = windowNumber,
                WindowName = focused == null ? null : $"{focused.titleContent.text} ({focused.GetType().Name})",
                Presses = presses,
                HandledEvents = handledEvents,
            };
        }

        private static string Read(JObject entry, KeyboardLayout layout, List<KeyPress> presses)
        {
            var text = entry.Value<string>("text");
            var keyName = entry.Value<string>("key");
            if ((text == null) == (keyName == null)) return "give exactly one of 'key' and 'text'.";
            if (text != null)
            {
                if (entry["modifiers"] is not null) return "'modifiers' applies only with 'key'.";
                for (var index = 0; index < text.Length; index++)
                {
                    var character = text[index];
                    if (!layout.TryFindKey(character, out var typed))
                    {
                        var isPair = char.IsSurrogatePair(text, index);
                        var shown = isPair ? text[index..(index + 2)] : character.ToString();
                        var codePoint = isPair ? char.ConvertToUtf32(text, index) : character;
                        return $"no single key types '{shown}' (U+{codePoint:X4}) on the current keyboard layout.";
                    }
                    presses.Add(new KeyPress($"'{character}'", typed.KeyCode, typed.Modifiers, character.ToString()));
                }
                return null;
            }

            var modifiers = new List<ModifierKey>();
            if (entry["modifiers"] is JArray modifierNames)
            {
                for (var index = 0; index < modifierNames.Count; index++)
                {
                    var modifier = modifierNames[index].Value<string>()?.ToLowerInvariant() switch
                    {
                        "command" => ModifierKey.Command,
                        "shift" => ModifierKey.Shift,
                        "option" => ModifierKey.Option,
                        "control" => ModifierKey.Control,
                        _ => (ModifierKey?)null,
                    };
                    if (modifier == null) return $"modifier '{modifierNames[index]}' is not command, shift, option or control.";
                    if (!modifiers.Contains(modifier.Value)) modifiers.Add(modifier.Value);
                }
            }
            else if (entry["modifiers"] is not null) return "'modifiers' is a list.";

            ushort keyCode;
            string characters;
            if (NamedKeys.TryGetValue(keyName, out var named))
            {
                keyCode = named.KeyCode;
                characters = named.Characters;
            }
            else if (keyName.Length == 1 && keyName[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                if (!layout.TryFindKey(char.ToLowerInvariant(keyName[0]), out var typed))
                    return $"no single key types '{char.ToLowerInvariant(keyName[0])}' on the current keyboard layout.";
                keyCode = typed.KeyCode;
                for (var index = 0; index < typed.Modifiers.Length; index++)
                    if (!modifiers.Contains(typed.Modifiers[index])) modifiers.Add(typed.Modifiers[index]);
                characters = layout.CharactersOf(keyCode, modifiers);
            }
            else return $"key '{keyName}' is not one of Return, Escape, Tab, Space, Delete, ForwardDelete, Left, Right, Up, Down, Home, End, PageUp, PageDown, F1 to F12, A to Z and 0 to 9.";

            var name = modifiers.Count == 0 ? keyName : $"{string.Join("+", modifiers)}+{keyName}";
            presses.Add(new KeyPress(name, keyCode, modifiers.ToArray(), characters));
            return null;
        }

        // macOS's virtual key codes (Events.h, kVK_*) and the characters AppKit gives each key's events
        // (NSEvent.h, the function key characters).
        private static readonly Dictionary<string, (ushort KeyCode, string Characters)> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Return"] = (36, "\r"),
            ["Tab"] = (48, "\t"),
            ["Space"] = (49, " "),
            ["Delete"] = (51, "\u007F"),
            ["Escape"] = (53, "\u001B"),
            ["ForwardDelete"] = (117, "\uF728"),
            ["Home"] = (115, "\uF729"),
            ["End"] = (119, "\uF72B"),
            ["PageUp"] = (116, "\uF72C"),
            ["PageDown"] = (121, "\uF72D"),
            ["Left"] = (123, "\uF702"),
            ["Right"] = (124, "\uF703"),
            ["Down"] = (125, "\uF701"),
            ["Up"] = (126, "\uF700"),
            ["F1"] = (122, "\uF704"),
            ["F2"] = (120, "\uF705"),
            ["F3"] = (99, "\uF706"),
            ["F4"] = (118, "\uF707"),
            ["F5"] = (96, "\uF708"),
            ["F6"] = (97, "\uF709"),
            ["F7"] = (98, "\uF70A"),
            ["F8"] = (100, "\uF70B"),
            ["F9"] = (101, "\uF70C"),
            ["F10"] = (109, "\uF70D"),
            ["F11"] = (103, "\uF70E"),
            ["F12"] = (111, "\uF70F"),
        };

        private sealed class KeyPlan
        {
            public long WindowNumber;
            public string WindowName;
            public List<KeyPress> Presses;
            public HandledGuiEvents HandledEvents;
        }

        private readonly struct KeyPress
        {
            public readonly string Name;
            public readonly ushort KeyCode;
            public readonly ModifierKey[] Modifiers;
            public readonly string Characters;

            public KeyPress(string name, ushort keyCode, ModifierKey[] modifiers, string characters)
            {
                Name = name;
                KeyCode = keyCode;
                Modifiers = modifiers;
                Characters = characters;
            }
        }
    }
}
