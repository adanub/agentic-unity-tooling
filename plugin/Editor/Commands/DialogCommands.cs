using System.Collections.Generic;
using System.Linq;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json.Linq;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// The editor's modal dialogs (<c>EditorUtility.DisplayDialog</c> and the like), seen and
    /// answered while they hold the main thread: the routes run on the request thread and read
    /// AppKit through <see cref="MainRunLoop"/>, macOS only. No static state that touches Unity: the
    /// type's static constructor would run on a request thread.
    /// </summary>
    public static class DialogCommands
    {
        private const int MainThreadTimeoutMs = 30_000;
        private const int DialogCloseTimeoutMs = 10_000;
        private const string NotSupported = "Dialogs are seen and answered on macOS only.";

        [McpRoute("dialog/list",
            "Lists the editor's open modal dialogs (EditorUtility.DisplayDialog and the like), each with its title, its message " +
            "and its buttons with their labels and whether each is enabled, and whether the editor is the active application. " +
            "Answers while a dialog holds the editor's main thread. macOS only.",
            RunOnRequestThread = true)]
        public static object List(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = NotSupported };
            return MainRunLoop.Run(() =>
            {
                var dialogs = ModalDialogs.Read();
                return new { editorIsActiveApplication = ObjectiveC.ApplicationIsActive, dialogs = Describe(dialogs) };
            }, MainThreadTimeoutMs);
        }

        [McpRoute("dialog/press",
            "Presses a button of an open modal dialog, found by the dialog's title and the button's label as dialog/list gives " +
            "them, with a left click at the button's centre posted into the editor's own event queue, so the button does all a " +
            "person's click does without the person's pointer moving. Args: title, button (both required). Refused, pressing " +
            "nothing, when no open dialog or more than one has the title, when no button of it or more than one has the label, " +
            "when the button is disabled, when the editor is not the active application, and while another gesture, " +
            "dialog press or row reveal runs; each refusal names what there is. Answers once the dialog's window has left the screen, with whether it " +
            "closed. macOS only.",
            RunOnRequestThread = true)]
        public static object Press(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = NotSupported };
            var title = args.Value<string>("title");
            var label = args.Value<string>("button");
            if (title == null || label == null) return new { error = "'title' and 'button' are both required." };
            return OneGestureAtATime.Run(() => Press(title, label, CallBudget.From(args)));
        }

        private static object Press(string title, string label, CallBudget budget)
        {
            var target = MainRunLoop.Run(() => FindButton(title, label), budget.RemainingMs(MainThreadTimeoutMs));
            if (target is not PressTarget press) return target;

            using var offScreen = WindowNotifications.ExpectOffScreen(press.WindowNumber);
            ObjectiveC.PostMouseEvent(MouseEventType.LeftMouseDown, press.WindowNumber, press.WindowCentre);
            ObjectiveC.PostMouseEvent(MouseEventType.LeftMouseUp, press.WindowNumber, press.WindowCentre);
            var closeTimeoutMs = budget.RemainingMs(DialogCloseTimeoutMs);
            var closed = offScreen.Wait(closeTimeoutMs);
            return closed
                ? new { title, pressed = label, dialogClosed = true }
                : new { title, pressed = label, dialogClosed = false, note = $"The dialog's window did not leave the screen within {closeTimeoutMs / 1000.0:0.#} s of the press. Read dialog/list." };
        }

        private sealed class PressTarget
        {
            public long WindowNumber;
            public NSPoint WindowCentre;
        }

        private static object FindButton(string title, string label)
        {
            var dialogs = ModalDialogs.Read();
            var titled = dialogs.Where(dialog => dialog.Title == title).ToList();
            if (titled.Count != 1)
                return new
                {
                    error = titled.Count == 0 ? $"No open dialog has the title '{title}'." : $"{titled.Count} open dialogs have the title '{title}'.",
                    dialogs = Describe(dialogs),
                };
            var dialog = titled[0];
            var labelled = dialog.Buttons.Where(button => button.Label == label).ToList();
            if (labelled.Count != 1)
                return new
                {
                    error = labelled.Count == 0 ? $"The dialog '{title}' has no button labelled '{label}'." : $"The dialog '{title}' has {labelled.Count} buttons labelled '{label}'.",
                    dialog = dialog.Describe(),
                };
            if (!labelled[0].Enabled)
                return new { error = $"The button '{label}' of the dialog '{title}' is disabled.", dialog = dialog.Describe() };
            if (!ObjectiveC.ApplicationIsActive)
                return new
                {
                    error = "The editor is not the active application. Bring it to the front first.",
                    dialog = dialog.Describe(),
                };
            return new PressTarget { WindowNumber = dialog.WindowNumber, WindowCentre = labelled[0].WindowCentre };
        }

        private static List<object> Describe(List<ModalDialog> dialogs)
        {
            var described = new List<object>(dialogs.Count);
            for (var index = 0; index < dialogs.Count; index++) described.Add(dialogs[index].Describe());
            return described;
        }
    }
}
