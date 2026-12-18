using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Adanub.UnityMcp.Editor.MacOS
{
    internal sealed class DialogButton
    {
        public string Label;
        public bool Enabled;
        public NSPoint WindowCentre;
    }

    internal sealed class ModalDialog
    {
        public long WindowNumber;
        public string Title;
        public string Message;
        public readonly List<DialogButton> Buttons = new();

        public DescribedDialog Describe()
        {
            var buttons = new List<DescribedButton>(Buttons.Count);
            for (var index = 0; index < Buttons.Count; index++)
                buttons.Add(new DescribedButton { Label = Buttons[index].Label, Enabled = Buttons[index].Enabled });
            return new DescribedDialog { Title = Title, Message = Message, Buttons = buttons };
        }
    }

    internal sealed class DescribedDialog
    {
        [JsonProperty("title")] public string Title;
        [JsonProperty("message")] public string Message;
        [JsonProperty("buttons")] public List<DescribedButton> Buttons;
    }

    internal sealed class DescribedButton
    {
        [JsonProperty("label")] public string Label;
        [JsonProperty("enabled")] public bool Enabled;
    }

    /// <summary>
    /// Reads the editor's open modal dialogs from AppKit. Call on the main thread only
    /// (<see cref="MainRunLoop.Run"/> from a request thread).
    /// </summary>
    internal static class ModalDialogs
    {
        // What EditorUtility.DisplayDialog and DisplayDialogComplex open: an NSAlert, whose window
        // is of this class, its own title empty, the alert's title and message the first and second
        // text fields of its content view, and its buttons NSButtons in an NSStackView. Tested with
        // isKindOfClass: because key-value observing gives the open window a subclass of its own
        // (NSKVONotifying__NSAlertPanel).
        private const string AlertWindowClass = "_NSAlertPanel";

        public static bool IsDialog(IntPtr window) => ObjectiveC.IsKindOf(window, AlertWindowClass);

        public static List<ModalDialog> Read()
        {
            var dialogs = new List<ModalDialog>();
            var windows = ObjectiveC.Pointer(ObjectiveC.Application, "windows");
            var count = ObjectiveC.Count(windows);
            for (var index = 0; index < count; index++)
            {
                var window = ObjectiveC.At(windows, index);
                if (IsDialog(window) && ObjectiveC.Bool(window, "isVisible")) dialogs.Add(Read(window));
            }
            return dialogs;
        }

        public static ModalDialog Read(IntPtr dialogWindow)
        {
            var dialog = new ModalDialog { WindowNumber = ObjectiveC.Long(dialogWindow, "windowNumber") };
            var texts = new List<string>();
            Walk(ObjectiveC.Pointer(dialogWindow, "contentView"), dialog, texts);
            dialog.Title = texts.Count > 0 ? texts[0] : "";
            dialog.Message = texts.Count > 1 ? string.Join("\n", texts.GetRange(1, texts.Count - 1)) : "";
            return dialog;
        }

        private static void Walk(IntPtr view, ModalDialog dialog, List<string> texts)
        {
            if (!ObjectiveC.Bool(view, "isHidden"))
            {
                if (ObjectiveC.IsKindOf(view, "NSButton"))
                {
                    var frameInWindow = ObjectiveC.Rect(view, "convertRect:toView:", ObjectiveC.Rect(view, "bounds"), IntPtr.Zero);
                    dialog.Buttons.Add(new DialogButton
                    {
                        Label = ObjectiveC.Text(ObjectiveC.Pointer(view, "title")),
                        Enabled = ObjectiveC.Bool(view, "isEnabled"),
                        WindowCentre = frameInWindow.Centre,
                    });
                }
                else if (ObjectiveC.IsKindOf(view, "NSTextField"))
                {
                    var text = ObjectiveC.Text(ObjectiveC.Pointer(view, "stringValue"));
                    if (!string.IsNullOrEmpty(text)) texts.Add(text);
                }
            }
            var subviews = ObjectiveC.Pointer(view, "subviews");
            var count = ObjectiveC.Count(subviews);
            for (var index = 0; index < count; index++) Walk(ObjectiveC.At(subviews, index), dialog, texts);
        }
    }
}
