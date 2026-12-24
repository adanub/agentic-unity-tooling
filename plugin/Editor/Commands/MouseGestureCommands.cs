using System;
using System.Collections.Generic;
using System.Diagnostics;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// A left click and a left-button drag in the editor's windows, posted as mouse events into the
    /// editor's own queue, each once the editor has handled the one before it
    /// (<see cref="PostedEvents"/>), so the windows do all a person's gesture does without the
    /// person's pointer moving. macOS only. No static state that touches Unity: the type's static
    /// constructor would run on a request thread.
    /// </summary>
    public static class MouseGestureCommands
    {
        private const int DrawTimeoutMs = 5_000;
        private const int HandlingTimeoutMs = 30_000;
        private const int ReleaseAfterStopTimeoutMs = 5_000;
        private const int CleanupTimeoutMs = 5_000;
        private const string NotSupported = "Clicks and drags are posted on macOS only.";

        private const string EndArgs =
            "A point is given as screen points from the top left of the main display, the frame unity_row_location answers in; " +
            "a row as hierarchyPath, or assetPath with projectArea where unity_row_location needs it, revealed and located as " +
            "unity_row_location does. modifiers, a list of command, shift, option and control, names the keys held down around the gesture.";

        private const string StoppedGestureReleaseDescription =
            "A gesture that stops after its button went down (a step not handled in time, or a dialog opening) posts a button " +
            "release where it went down, so the editor is not left holding it: for a click that completes the click, and for a " +
            "drag it drops onto the start, or clicks there before the drag has begun. The answer's releaseHandled, present only then, says whether " +
            "the editor handled that release, and postedEventsMayStillAct that events it has not handled stay queued and may " +
            "still take effect.";

        [McpRoute("gesture/click",
            "Clicks the left mouse button at a screen point or on a Hierarchy row or Project window item, at its centre. " +
            "Args: x and y, or hierarchyPath, or assetPath (with projectArea for a folder in the two-column layout). " + EndArgs + " " +
            "The click goes to the editor's window at the point, and is refused when another application's window, or none, is " +
            "there. Answers once the editor has handled the button release, or once a modal dialog opens. " + StoppedGestureReleaseDescription + " " +
            "Refused when the editor is not the active application, since posted events then do nothing, while a modal dialog is " +
            "open, and while another gesture, dialog press or row reveal runs. macOS only.",
            RunOnRequestThread = true)]
        public static object Click(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = NotSupported };
            var point = GestureEnd.Read(args, "", "point", takesPlacement: false);
            if (point.Refusal is not null) return new { error = point.Refusal };
            var modifiers = new List<ModifierKey>();
            var modifierRefusal = ModifierArgs.ReadOrRefusal(args["modifiers"], modifiers);
            if (modifierRefusal is not null) return new { error = modifierRefusal };
            return OneGestureAtATime.Run(() => Run("click", new[] { point }, modifiers, CallBudget.From(args)));
        }

        [McpRoute("gesture/drag",
            "Drags with the left mouse button from a screen point or row to a screen point or row: the button goes down at the " +
            "start, the pointer moves 8 points towards the end (Unity starts a drag past 6), then to the end, and the button is " +
            "released there. Args: fromX and fromY, or fromHierarchyPath, or fromAssetPath (with fromProjectArea); toX and toY, or " +
            "toHierarchyPath, or toAssetPath (with toProjectArea); toPlacement, for a row end: 'onto' (default, its centre), " +
            "'above' or 'below' (2 points inside its top or bottom edge, within the 4-point band in which Unity's tree views drop " +
            "between rows). " + EndArgs + " Both rows are revealed and located in one draw, and the drag is refused when they " +
            "cannot be shown at once. Every event goes to the editor's window at the start, as AppKit sends a drag's events to the " +
            "window the button went down in. Answers once the editor has handled the button release, or once a modal dialog " +
            "opens. " + StoppedGestureReleaseDescription + " Refused when the editor is not the active application, while a modal dialog is open, " +
            "and while another gesture, dialog press or row reveal runs. macOS only.",
            RunOnRequestThread = true)]
        public static object Drag(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = NotSupported };
            var start = GestureEnd.Read(args, "from", "start", takesPlacement: false);
            if (start.Refusal is not null) return new { error = start.Refusal };
            var end = GestureEnd.Read(args, "to", "end", takesPlacement: true);
            if (end.Refusal is not null) return new { error = end.Refusal };
            var modifiers = new List<ModifierKey>();
            var modifierRefusal = ModifierArgs.ReadOrRefusal(args["modifiers"], modifiers);
            if (modifierRefusal is not null) return new { error = modifierRefusal };
            return OneGestureAtATime.Run(() => Run("drag", new[] { start, end }, modifiers, CallBudget.From(args)));
        }

        private static object Run(string gesture, GestureEnd[] ends, List<ModifierKey> modifiers, CallBudget budget)
        {
            var locations = new RowLocation[ends.Length];
            for (var index = 0; index < ends.Length; index++)
                if (!ends[index].IsPoint) locations[index] = new RowLocation();
            var handledEvents = new HandledGuiEvents();
            try
            {
                var started = McpBridgeServer.RunOnMainThread(() => StartLocating(ends, locations), budget.RemainingMs(int.MaxValue));
                if (started is not null) return started;
                var drawTimeoutMs = budget.RemainingMs(DrawTimeoutMs);
                var drawn = new bool[locations.Length];
                for (var index = 0; index < locations.Length; index++)
                    drawn[index] = locations[index] is null || locations[index].WaitForDraw(drawTimeoutMs);

                var planned = McpBridgeServer.RunOnMainThread(() => Plan(gesture, ends, modifiers, locations, drawn, drawTimeoutMs, handledEvents),
                    budget.RemainingMs(int.MaxValue));
                return planned is GesturePlan plan ? Post(gesture, plan, budget) : planned;
            }
            finally
            {
                MainRunLoop.RunOrRunAtNextUpdate(() =>
                {
                    for (var index = 0; index < locations.Length; index++) locations[index]?.Unhook();
                    handledEvents.Unhook();
                }, CleanupTimeoutMs);
            }
        }

        private static object Post(string gesture, GesturePlan plan, CallBudget budget)
        {
            var handledEvents = plan.HandledEvents;
            var inDragSession = false;
            var posted = new List<string>();
            for (var index = 0; index < plan.Steps.Count; index++)
            {
                var step = plan.Steps[index];
                var stepTimeoutMs = budget.RemainingMs(HandlingTimeoutMs);
                var budgetSpentBeforeStep = budget.IsSpent;
                var outcome = budgetSpentBeforeStep ? HandledGuiEvents.Outcome.TimedOut : PostStep(step, plan, handledEvents, stepTimeoutMs, ref inDragSession);
                if (!budgetSpentBeforeStep) posted.Add(step.Name);
                if (outcome == HandledGuiEvents.Outcome.Met) continue;

                var notPosted = new List<string>();
                for (var later = budgetSpentBeforeStep ? index : index + 1; later < plan.Steps.Count; later++) notPosted.Add(plan.Steps[later].Name);
                var dialogOpened = outcome == HandledGuiEvents.Outcome.DialogOpened;
                var stopReason = dialogOpened
                    ? $"A modal dialog opened while the editor handled the {step.Name}: it is listed after this result. Answer it with unity_dialog_press."
                    : budgetSpentBeforeStep
                        ? $"The call's {budget.TotalMs / 1000.0:0.#} s ran out before the {step.Name} was posted."
                        : $"No window of the editor handled the {step.Name} within {stepTimeoutMs / 1000.0:0.#} s.";

                var buttonHeld = posted.Contains(ButtonPress) && !posted.Contains(ButtonRelease);
                var releaseHandled = false;
                var releaseNote = "";
                if (buttonHeld)
                {
                    // A dialog's own loop takes the release's marker at once, so with a dialog open
                    // the marker shows nothing about whether a window took the release.
                    releaseHandled = ReleaseWhereTheButtonWentDown(plan) == PostedEventOutcome.Handled && !dialogOpened && !DialogEventLog.AnyDialogOpen;
                    if (gesture == "click")
                    {
                        notPosted.Remove(ButtonRelease);
                        posted.Add(ButtonRelease);
                        releaseNote = " The click's button release was posted where the button went down";
                    }
                    else
                    {
                        posted.Add(ReleaseAtTheStart);
                        releaseNote = inDragSession
                            ? " A button release was posted at the start, which the drag session takes as its drop onto what is there"
                            : handledEvents.DragPreparedByLastMouseDrag
                                ? " A button release was posted at the start, which Unity's drag session takes as its drop onto what is " +
                                  "there if the session has started, and which otherwise ends a click there"
                                : " A button release was posted at the start, which ends a click there";
                    }
                    releaseNote += releaseHandled
                        ? ", and the editor handled it."
                        : dialogOpened || DialogEventLog.AnyDialogOpen
                            ? "; whether a window takes it is known only once the dialog is answered."
                            : $"; the editor had not handled it within {ReleaseAfterStopTimeoutMs / 1000} s.";
                }

                var modifiersReleased = ReleaseModifiersLeftDown(plan, index, budgetSpentBeforeStep, out var modifierReleasesHandled);
                modifierReleasesHandled &= !dialogOpened && !DialogEventLog.AnyDialogOpen;
                for (var released = 0; released < modifiersReleased.Count; released++)
                {
                    notPosted.Remove(modifiersReleased[released]);
                    posted.Add(modifiersReleased[released]);
                }
                if (modifiersReleased.Count > 0) releaseNote += $" Posted after the stop, as the keys were left down: {string.Join(", ", modifiersReleased)}.";

                // A release's marker follows every event posted before it on the one queue, so a
                // handled release shows those were handled too.
                var postedEventsMayStillAct = modifiersReleased.Count > 0 ? !modifierReleasesHandled : buttonHeld ? !releaseHandled : outcome == HandledGuiEvents.Outcome.TimedOut && !budgetSpentBeforeStep;
                var stillQueuedNote = postedEventsMayStillAct
                    ? " Events the editor has not handled stay in its queue and are handled once it is free, so the gesture may still " +
                      "take effect: read the editor's state before sending it again."
                    : "";
                var stoppedAnswer = new Dictionary<string, object>();
                if (!dialogOpened) stoppedAnswer["error"] = stopReason + releaseNote + stillQueuedNote;
                stoppedAnswer["gesture"] = gesture;
                stoppedAnswer["ends"] = plan.Ends;
                if (dialogOpened) stoppedAnswer["handled"] = false;
                stoppedAnswer["posted"] = posted;
                stoppedAnswer["notPosted"] = notPosted;
                if (buttonHeld) stoppedAnswer["releaseHandled"] = releaseHandled;
                stoppedAnswer["postedEventsMayStillAct"] = postedEventsMayStillAct;
                if (dialogOpened) stoppedAnswer["note"] = stopReason + releaseNote + stillQueuedNote;
                return stoppedAnswer;
            }
            return gesture == "drag"
                ? new { gesture, ends = plan.Ends, handled = true, dragSession = inDragSession, posted }
                : new { gesture, ends = plan.Ends, handled = true, posted };
        }

        private static HandledGuiEvents.Outcome PostStep(GestureStep step, GesturePlan plan, HandledGuiEvents handledEvents, int timeoutMs, ref bool inDragSession)
        {
            if (step.Kind == StepKind.ModifierChange)
                return PostedEvents.PostModifierAndWaitUntilSeen(step.Modifier, step.PressStepIndex < 0, step.Flags, timeoutMs) switch
                {
                    PostedEventOutcome.Handled => HandledGuiEvents.Outcome.Met,
                    PostedEventOutcome.DialogOpened => HandledGuiEvents.Outcome.DialogOpened,
                    _ => HandledGuiEvents.Outcome.TimedOut,
                };
            var postedEvent = ObjectiveC.MouseEvent(step.Type, plan.WindowNumber, step.WindowPoint, step.Flags);
            handledEvents.ForgetEventsSeenSoFar();
            switch (step.Kind)
            {
                case StepKind.ThresholdMove:
                {
                    ObjectiveC.Post(postedEvent);
                    // A prepared drag's session can start while Unity handles the move or a
                    // little later; either way its first DragUpdated shows it running, and only
                    // a running session takes the posted release.
                    var outcome = handledEvents.WaitUntil(
                        seen => seen.HasBegun(EventType.DragUpdated) || (seen.WasHandled(EventType.MouseDrag) && !seen.DragPreparedByLastMouseDrag),
                        timeoutMs);
                    inDragSession = handledEvents.HasBegun(EventType.DragUpdated);
                    return outcome;
                }
                case StepKind.MoveToEnd when inDragSession:
                    // A drag session takes mouse events without handing them to a window, so
                    // nothing shows this one handled; the release posted after it is taken after it.
                    ObjectiveC.Post(postedEvent);
                    return HandledGuiEvents.Outcome.Met;
                case StepKind.Release when inDragSession:
                {
                    // A drag session leaves the marker queued until it has ended with its drop,
                    // which can open a modal dialog (Unity refusing to restructure a prefab instance).
                    var outcome = PostedEvents.PostAndWaitUntilHandled(postedEvent, plan.WindowNumber, timeoutMs) switch
                    {
                        PostedEventOutcome.Handled => HandledGuiEvents.Outcome.Met,
                        PostedEventOutcome.DialogOpened => HandledGuiEvents.Outcome.DialogOpened,
                        _ => HandledGuiEvents.Outcome.TimedOut,
                    };
                    if (outcome != HandledGuiEvents.Outcome.Met) return outcome;
                    return handledEvents.WaitForAnUpdate(timeoutMs);
                }
                default:
                {
                    ObjectiveC.Post(postedEvent);
                    var handledType = step.Kind switch
                    {
                        StepKind.Press => EventType.MouseDown,
                        StepKind.Release => EventType.MouseUp,
                        _ => EventType.MouseDrag,
                    };
                    return handledEvents.WaitUntil(seen => seen.WasHandled(handledType), timeoutMs);
                }
            }
        }

        // Every key up is posted, whatever the waits answer; together they wait at most ReleaseAfterStopTimeoutMs.
        private static List<string> ReleaseModifiersLeftDown(GesturePlan plan, int stoppedStep, bool stoppedBeforePosting, out bool allHandled)
        {
            var released = new List<string>();
            allHandled = true;
            var elapsed = Stopwatch.StartNew();
            var firstNotPosted = stoppedBeforePosting ? stoppedStep : stoppedStep + 1;
            for (var index = firstNotPosted; index < plan.Steps.Count; index++)
            {
                var step = plan.Steps[index];
                if (step.Kind != StepKind.ModifierChange || step.PressStepIndex < 0 || step.PressStepIndex >= firstNotPosted) continue;
                allHandled &= PostedEvents.PostModifierAndWaitUntilSeen(step.Modifier, false, step.Flags,
                    (int)Math.Max(0, ReleaseAfterStopTimeoutMs - elapsed.ElapsedMilliseconds)) == PostedEventOutcome.Handled;
                released.Add(step.Name);
            }
            return released;
        }

        private static PostedEventOutcome ReleaseWhereTheButtonWentDown(GesturePlan plan)
        {
            var elapsed = Stopwatch.StartNew();
            var release = ObjectiveC.MouseEvent(MouseEventType.LeftMouseUp, plan.WindowNumber, plan.ButtonDownPoint, plan.HeldFlags);
            var outcome = PostedEvents.PostAndWaitUntilHandled(release, plan.WindowNumber, ReleaseAfterStopTimeoutMs);
            if (outcome != PostedEventOutcome.Handled) return outcome;
            return plan.HandledEvents.WaitForAnUpdate((int)Math.Max(0, ReleaseAfterStopTimeoutMs - elapsed.ElapsedMilliseconds)) switch
            {
                HandledGuiEvents.Outcome.Met => PostedEventOutcome.Handled,
                HandledGuiEvents.Outcome.DialogOpened => PostedEventOutcome.DialogOpened,
                _ => PostedEventOutcome.TimedOut,
            };
        }

        private static object StartLocating(GestureEnd[] ends, RowLocation[] locations)
        {
            if (DialogEventLog.AnyDialogOpen)
                return new { error = "A modal dialog is open, and AppKit gives a click outside it to no window. Answer it with unity_dialog_press." };
            if (!ObjectiveC.ApplicationIsActive)
                return new { error = "The editor is not the active application, and events posted to it then do nothing. Bring it to the front first." };
            for (var index = 0; index < ends.Length; index++)
            {
                var end = ends[index];
                if (end.IsPoint) continue;
                var refusal = locations[index].StartOrRefusal(end.HierarchyPath, end.AssetPath, end.ProjectArea);
                if (refusal is not null) return new { error = $"The {end.Name} row: {refusal}" };
            }
            return null;
        }

        private static object Plan(string gesture, GestureEnd[] ends, List<ModifierKey> modifiers, RowLocation[] locations, bool[] drawn, int drawTimeoutMs, HandledGuiEvents handledEvents)
        {
            var screenPoints = new Vector2[ends.Length];
            var described = new List<object>(ends.Length);
            string refusal = null;
            for (var index = 0; index < ends.Length; index++)
            {
                var end = ends[index];
                if (end.IsPoint)
                {
                    screenPoints[index] = end.Point;
                    described.Add(new { end = end.Name, point = new { end.Point.x, end.Point.y } });
                    continue;
                }
                // Every location is finished, which unhooks it from its window, before any refusal.
                var row = locations[index].Finish(drawn[index], drawTimeoutMs);
                if (locations[index].FoundRect is not { } rect)
                {
                    refusal ??= $"The {end.Name} row: {JObject.FromObject(row).Value<string>("error")}" +
                                (ends.Length > 1 ? " Two rows of one window are shown at once only when the window can hold both." : "");
                    continue;
                }
                if (end.Placement != "onto" && locations[index].IsInAssetPane)
                {
                    refusal ??= $"The {end.Name} is an item of the Project window's asset pane, which drops only onto an item, never above or below it.";
                    continue;
                }
                screenPoints[index] = AimedPoint(rect, end.Placement);
                described.Add(new { end = end.Name, row, placement = end.Placement, aimedAt = new { screenPoints[index].x, screenPoints[index].y } });
            }
            if (refusal is not null) return new { error = refusal };
            if (!ObjectiveC.ApplicationIsActive)
                return new { error = "The editor stopped being the active application while the rows were located. Bring it to the front first." };

            if (modifiers.Count > 0 && !ObjectiveC.MayPostToSession)
                return new { error = "Holding a modifier key around a mouse gesture needs macOS's Accessibility permission for the Unity editor (System Settings > Privacy & Security > Accessibility), which it does not have." };

            var mainDisplayHeight = ObjectiveC.MainDisplayHeight;
            var start = screenPoints[0];
            var windowNumber = ObjectiveC.WindowNumberAt(AppKitScreenPoint(start, mainDisplayHeight));
            var window = windowNumber == 0 ? IntPtr.Zero : ObjectiveC.WindowOfApplicationWithNumber(windowNumber);
            if (window == IntPtr.Zero)
                return new { error = $"No window of the editor is at the {ends[0].Name} ({start.x}, {start.y}): another application's window, or none, is there.", ends = described };
            var frame = ObjectiveC.Rect(window, "frame");
            NSPoint InWindow(Vector2 screenPoint)
            {
                var appKit = AppKitScreenPoint(screenPoint, mainDisplayHeight);
                return new NSPoint { X = appKit.X - frame.X, Y = appKit.Y - frame.Y };
            }

            var plan = new GesturePlan { WindowNumber = windowNumber, Ends = described, HandledEvents = handledEvents, ButtonDownPoint = InWindow(start) };
            for (var index = 0; index < modifiers.Count; index++)
            {
                plan.HeldFlags |= ModifierFlags.Of(modifiers[index]);
                plan.Steps.Add(new GestureStep($"{modifiers[index]} key going down", modifiers[index], plan.HeldFlags, -1));
            }
            var held = plan.HeldFlags;
            if (gesture == "click")
            {
                plan.Steps.Add(new GestureStep(ButtonPress, StepKind.Press, MouseEventType.LeftMouseDown, InWindow(start), held));
                plan.Steps.Add(new GestureStep(ButtonRelease, StepKind.Release, MouseEventType.LeftMouseUp, InWindow(start), held));
            }
            else
            {
                var finish = screenPoints[1];
                if (finish == start) return new { error = "The drag's start and end are the same point.", ends = described };
                var pastDragThreshold = start + (finish - start).normalized * DragStartDistance;
                plan.Steps.Add(new GestureStep(ButtonPress, StepKind.Press, MouseEventType.LeftMouseDown, InWindow(start), held));
                plan.Steps.Add(new GestureStep("move past the drag threshold", StepKind.ThresholdMove, MouseEventType.LeftMouseDragged, InWindow(pastDragThreshold), held));
                plan.Steps.Add(new GestureStep("move to the end", StepKind.MoveToEnd, MouseEventType.LeftMouseDragged, InWindow(finish), held));
                plan.Steps.Add(new GestureStep(ButtonRelease, StepKind.Release, MouseEventType.LeftMouseUp, InWindow(finish), held));
            }
            var flagsLeft = held;
            for (var index = modifiers.Count - 1; index >= 0; index--)
            {
                flagsLeft &= ~ModifierFlags.Of(modifiers[index]);
                plan.Steps.Add(new GestureStep($"{modifiers[index]} key going up", modifiers[index], flagsLeft, index));
            }
            var hookRefusal = handledEvents.HookOrRefusal();
            return hookRefusal is null ? plan : new { error = hookRefusal };
        }

        private const string ButtonPress = "button press";
        private const string ButtonRelease = "button release";
        private const string ReleaseAtTheStart = "button release at the start";

        // Unity starts a drag once the pointer is more than 6 points from where the button went
        // down (DragAndDropDelay.CanStartDrag).
        private const float DragStartDistance = 8f;

        // Unity's tree views drop above or below a row that can hold children within 4 points of its
        // top or bottom edge (TreeViewGUI.k_HalfDropBetweenHeight), and within half the row's height
        // of a row that cannot.
        private const float PointsInsideDropBand = 2f;

        private static Vector2 AimedPoint(Rect rect, string placement) => placement switch
        {
            "above" => new Vector2(rect.center.x, rect.yMin + PointsInsideDropBand),
            "below" => new Vector2(rect.center.x, rect.yMax - PointsInsideDropBand),
            _ => rect.center,
        };

        private static NSPoint AppKitScreenPoint(Vector2 pointFromTop, double mainDisplayHeight) =>
            new() { X = pointFromTop.x, Y = mainDisplayHeight - pointFromTop.y };

        private sealed class GesturePlan
        {
            public long WindowNumber;
            public List<object> Ends;
            public HandledGuiEvents HandledEvents;
            public NSPoint ButtonDownPoint;
            public ulong HeldFlags;
            public readonly List<GestureStep> Steps = new();
        }

        private enum StepKind
        {
            ModifierChange,
            Press,
            ThresholdMove,
            MoveToEnd,
            Release,
        }

        private readonly struct GestureStep
        {
            public readonly string Name;
            public readonly StepKind Kind;
            public readonly MouseEventType Type;
            public readonly NSPoint WindowPoint;
            public readonly ulong Flags;
            public readonly ModifierKey Modifier;
            public readonly int PressStepIndex;

            /// <summary>A modifier key going up, whose going down is the step at <paramref name="pressStepIndex"/>, or going down, with -1 there.</summary>
            public GestureStep(string name, ModifierKey modifier, ulong flagsAfter, int pressStepIndex) : this(name, StepKind.ModifierChange, default, default, flagsAfter)
            {
                Modifier = modifier;
                PressStepIndex = pressStepIndex;
            }

            public GestureStep(string name, StepKind kind, MouseEventType type, NSPoint windowPoint, ulong flags)
            {
                Flags = flags;
                Modifier = default;
                PressStepIndex = -1;
                Name = name;
                Kind = kind;
                Type = type;
                WindowPoint = windowPoint;
            }
        }

        private sealed class GestureEnd
        {
            public string Name;
            public bool IsPoint;
            public Vector2 Point;
            public string HierarchyPath;
            public string AssetPath;
            public string ProjectArea;
            public string Placement;
            public string Refusal;

            public static GestureEnd Read(JObject args, string prefix, string name, bool takesPlacement)
            {
                string Key(string argument) => prefix.Length == 0 ? argument : prefix + char.ToUpperInvariant(argument[0]) + argument[1..];
                var x = args.Value<float?>(Key("x"));
                var y = args.Value<float?>(Key("y"));
                var end = new GestureEnd
                {
                    Name = name,
                    IsPoint = x != null || y != null,
                    HierarchyPath = args.Value<string>(Key("hierarchyPath")),
                    AssetPath = args.Value<string>(Key("assetPath")),
                    ProjectArea = args.Value<string>(Key("projectArea")),
                    Placement = takesPlacement ? args.Value<string>(Key("placement")) ?? "onto" : "onto",
                };
                var given = (end.IsPoint ? 1 : 0) + (string.IsNullOrEmpty(end.HierarchyPath) ? 0 : 1) + (string.IsNullOrEmpty(end.AssetPath) ? 0 : 1);
                if (given != 1)
                    end.Refusal = $"Give the {name} as exactly one of '{Key("x")}' with '{Key("y")}', '{Key("hierarchyPath")}' and '{Key("assetPath")}'.";
                else if (end.IsPoint && (x == null || y == null))
                    end.Refusal = $"Give both '{Key("x")}' and '{Key("y")}' for the {name}.";
                else if (end.ProjectArea is not null && string.IsNullOrEmpty(end.AssetPath))
                    end.Refusal = $"'{Key("projectArea")}' applies only with '{Key("assetPath")}'.";
                else if (end.Placement is not ("onto" or "above" or "below"))
                    end.Refusal = $"'{Key("placement")}' is 'onto', 'above' or 'below'.";
                else if (end.IsPoint && end.Placement != "onto")
                    end.Refusal = $"'{Key("placement")}' applies only to a row.";
                if (end.IsPoint && end.Refusal is null) end.Point = new Vector2(x.Value, y.Value);
                return end;
            }
        }
    }
}
