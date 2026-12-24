using System;
using System.Runtime.InteropServices;

namespace Adanub.UnityMcp.Editor.MacOS
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct NSPoint
    {
        public double X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NSRect
    {
        public double X, Y, Width, Height;
        public NSPoint Centre => new() { X = X + Width / 2, Y = Y + Height / 2 };
    }

    /// <summary>
    /// The Objective-C runtime calls the bridge makes into AppKit, macOS only. Callers check
    /// <see cref="IsSupported"/> first; on another operating system no native code here is called.
    /// </summary>
    internal static class ObjectiveC
    {
        private const string Runtime = "/usr/lib/libobjc.dylib";

        public static bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        // An NSRect is 32 bytes: x86-64 returns it through memory, which only objc_msgSend_stret
        // handles, while arm64 returns it in registers through objc_msgSend itself.
        private static readonly bool RectReturnsThroughMemory = RuntimeInformation.ProcessArchitecture == Architecture.X64;

        [DllImport(Runtime)] private static extern IntPtr objc_getClass(string name);
        [DllImport(Runtime)] private static extern IntPtr sel_registerName(string name);
        [DllImport(Runtime)] private static extern IntPtr object_getClassName(IntPtr instance);

        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector, IntPtr argument);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector, ulong argument);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern long SendLong(IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern double SendDouble(IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SendBool(IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SendBool(IntPtr receiver, IntPtr selector, IntPtr argument);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr argument, [MarshalAs(UnmanagedType.I1)] bool flag);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern NSRect SendRect(IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern NSRect SendRect(IntPtr receiver, IntPtr selector, NSRect rect, IntPtr view);
        [DllImport(Runtime, EntryPoint = "objc_msgSend_stret")] private static extern void SendRectThroughMemory(out NSRect result, IntPtr receiver, IntPtr selector);
        [DllImport(Runtime, EntryPoint = "objc_msgSend_stret")] private static extern void SendRectThroughMemory(out NSRect result, IntPtr receiver, IntPtr selector, NSRect rect, IntPtr view);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector, ulong mask, IntPtr block);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr argument);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern long SendLong(IntPtr receiver, IntPtr selector, NSPoint point, long windowNumber);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendApplicationDefinedEvent(IntPtr receiver, IntPtr selector, ulong type, NSPoint location, ulong modifierFlags,
            double timestamp, long windowNumber, IntPtr context, short subtype, long data1, long data2);
        [DllImport(Runtime, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendMouseEvent(IntPtr receiver, IntPtr selector, ulong type, NSPoint location, ulong modifierFlags,
            double timestamp, long windowNumber, IntPtr context, long eventNumber, long clickCount, float pressure);

        public static IntPtr Class(string name) => objc_getClass(name);
        public static IntPtr Selector(string name) => sel_registerName(name);
        public static string ClassName(IntPtr instance) => Marshal.PtrToStringAnsi(object_getClassName(instance));

        public static IntPtr Pointer(IntPtr receiver, string selector) => SendPointer(receiver, sel_registerName(selector));
        public static IntPtr Pointer(IntPtr receiver, string selector, ulong argument) => SendPointer(receiver, sel_registerName(selector), argument);
        public static long Long(IntPtr receiver, string selector) => SendLong(receiver, sel_registerName(selector));
        public static double Double(IntPtr receiver, string selector) => SendDouble(receiver, sel_registerName(selector));
        public static bool Bool(IntPtr receiver, string selector) => SendBool(receiver, sel_registerName(selector));
        public static bool IsKindOf(IntPtr instance, string className) => SendBool(instance, sel_registerName("isKindOfClass:"), objc_getClass(className));

        public static NSRect Rect(IntPtr receiver, string selector)
        {
            if (!RectReturnsThroughMemory) return SendRect(receiver, sel_registerName(selector));
            SendRectThroughMemory(out var result, receiver, sel_registerName(selector));
            return result;
        }

        public static NSRect Rect(IntPtr receiver, string selector, NSRect rect, IntPtr view)
        {
            if (!RectReturnsThroughMemory) return SendRect(receiver, sel_registerName(selector), rect, view);
            SendRectThroughMemory(out var result, receiver, sel_registerName(selector), rect, view);
            return result;
        }

        public static string Text(IntPtr nsString) =>
            nsString == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(SendPointer(nsString, sel_registerName("UTF8String")));

        public static IntPtr Application => SendPointer(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));

        public static bool ApplicationIsActive => Bool(Application, "isActive");

        public static long Count(IntPtr nsArray) => Long(nsArray, "count");

        public static IntPtr At(IntPtr nsArray, long index) => Pointer(nsArray, "objectAtIndex:", (ulong)index);

        public static double Uptime => Double(Pointer(Class("NSProcessInfo"), "processInfo"), "systemUptime");

        /// <summary>
        /// Posts an event into the application's own event queue (<c>postEvent:atStart:</c>), which
        /// AppKit delivers as it would a person's, without moving the person's pointer.
        /// </summary>
        public static void Post(IntPtr nsEvent) => SendVoid(Application, sel_registerName("postEvent:atStart:"), nsEvent, false);

        /// <summary><paramref name="windowPoint"/> is in the window's own coordinates, origin bottom left; <paramref name="flags"/> are the modifier keys held (<see cref="ModifierFlags"/>).</summary>
        public static IntPtr MouseEvent(MouseEventType type, long windowNumber, NSPoint windowPoint, ulong flags = 0) =>
            SendMouseEvent(Class("NSEvent"),
                sel_registerName("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                (ulong)type, windowPoint, flags, Uptime, windowNumber, IntPtr.Zero, 0, 1, type == MouseEventType.LeftMouseUp ? 0f : 1f);

        public static void PostMouseEvent(MouseEventType type, long windowNumber, NSPoint windowPoint) => Post(MouseEvent(type, windowNumber, windowPoint));

        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const uint FlagsChangedEventType = 12;

        [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, [MarshalAs(UnmanagedType.I1)] bool keyDown);
        // UniChar text is UTF-16: without CharSet.Unicode a char[] is marshalled as one-byte ANSI.
        [DllImport(CoreGraphics, CharSet = CharSet.Unicode)] private static extern void CGEventKeyboardSetUnicodeString(IntPtr keyEvent, long length, char[] text);
        [DllImport(CoreGraphics)] private static extern void CGEventSetFlags(IntPtr keyEvent, ulong flags);
        [DllImport(CoreGraphics)] private static extern void CGEventSetType(IntPtr keyEvent, uint type);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr instance);

        /// <summary>
        /// A key going down or up, carrying <paramref name="characters"/> and the modifier
        /// <paramref name="flags"/> (<see cref="ModifierFlags"/>). Built as a CoreGraphics keyboard event and
        /// wrapped as an NSEvent: one built with <c>keyEventWithType:</c> was measured to reach no control.
        /// </summary>
        public static IntPtr KeyEvent(ushort keyCode, bool down, ulong flags, string characters) =>
            WrappedKeyboardEvent(keyCode, down, flags, characters, flagsChanged: false);

        /// <summary>A modifier key going down or up: AppKit's flags-changed event, carrying the modifier flags held after it.</summary>
        public static IntPtr ModifierKeyEvent(ushort keyCode, ulong flagsAfter) =>
            WrappedKeyboardEvent(keyCode, true, flagsAfter, null, flagsChanged: true);

        [DllImport(CoreGraphics)] private static extern void CGEventPost(uint tap, IntPtr sessionEvent);
        [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightPostEventAccess();
        private const uint HidEventTap = 0;

        /// <summary>Whether macOS lets the editor post events to the login session (its Accessibility permission); asks the person nothing.</summary>
        public static bool MayPostToSession => CGPreflightPostEventAccess();

        /// <summary>
        /// Presses or releases a modifier key for the whole login session, as a person's keyboard
        /// does. Unity gives a mouse event the modifiers the session's keyboard state holds, never the
        /// ones the event carries, so a key posted into the application's own queue changes none.
        /// </summary>
        public static void PostModifierKeyToSession(ushort keyCode, bool down, ulong flagsAfter)
        {
            var keyboardEvent = CGEventCreateKeyboardEvent(IntPtr.Zero, keyCode, down);
            try
            {
                CGEventSetType(keyboardEvent, FlagsChangedEventType);
                CGEventSetFlags(keyboardEvent, flagsAfter);
                CGEventPost(HidEventTap, keyboardEvent);
            }
            finally
            {
                CFRelease(keyboardEvent);
            }
        }

        public const ulong FlagsChangedType = FlagsChangedEventType;

        private static IntPtr WrappedKeyboardEvent(ushort keyCode, bool down, ulong flags, string characters, bool flagsChanged)
        {
            var keyboardEvent = CGEventCreateKeyboardEvent(IntPtr.Zero, keyCode, down);
            try
            {
                if (flagsChanged) CGEventSetType(keyboardEvent, FlagsChangedEventType);
                else CGEventKeyboardSetUnicodeString(keyboardEvent, characters.Length, characters.ToCharArray());
                CGEventSetFlags(keyboardEvent, flags);
                return SendPointer(Class("NSEvent"), sel_registerName("eventWithCGEvent:"), keyboardEvent);
            }
            finally
            {
                CFRelease(keyboardEvent);
            }
        }

        /// <summary>The number of the application's key window, which AppKit sends key events to, or 0.</summary>
        public static long KeyWindowNumber
        {
            get
            {
                var keyWindow = Pointer(Application, "keyWindow");
                return keyWindow == IntPtr.Zero ? 0 : Long(keyWindow, "windowNumber");
            }
        }

        public const ulong ApplicationDefinedEventType = 15;

        public static IntPtr ApplicationDefinedEvent(long windowNumber, short subtype, long data1) =>
            SendApplicationDefinedEvent(Class("NSEvent"),
                sel_registerName("otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
                ApplicationDefinedEventType, default, 0, Uptime, windowNumber, IntPtr.Zero, subtype, data1, 0);

        /// <summary>
        /// Adds a handler that AppKit calls on the main thread with each event of
        /// <paramref name="eventMask"/> the application dispatches through <c>sendEvent:</c>, before
        /// dispatching it; the handler returns the event to dispatch it, or zero to drop it.
        /// <paramref name="handlerBlock"/> is an Objective-C block.
        /// </summary>
        public static IntPtr AddLocalMonitor(ulong eventMask, IntPtr handlerBlock) =>
            SendPointer(Class("NSEvent"), sel_registerName("addLocalMonitorForEventsMatchingMask:handler:"), eventMask, handlerBlock);

        public static void RemoveLocalMonitor(IntPtr monitor) => SendVoid(Class("NSEvent"), sel_registerName("removeMonitor:"), monitor);

        /// <summary>
        /// The number of the frontmost window of any application at <paramref name="screenPoint"/>,
        /// in AppKit's screen coordinates (origin the bottom left of the main display), or 0.
        /// </summary>
        public static long WindowNumberAt(NSPoint screenPoint) =>
            SendLong(Class("NSWindow"), sel_registerName("windowNumberAtPoint:belowWindowWithWindowNumber:"), screenPoint, 0);

        public static IntPtr WindowOfApplicationWithNumber(long windowNumber) => Pointer(Application, "windowWithWindowNumber:", (ulong)windowNumber);

        /// <summary>
        /// The height of the display holding the menu bar, the first of <c>NSScreen.screens</c>. Screen
        /// points measured from the top start at its top left, AppKit's screen coordinates at its
        /// bottom left.
        /// </summary>
        public static double MainDisplayHeight => Rect(At(Pointer(Class("NSScreen"), "screens"), 0), "frame").Height;
    }

    /// <summary>The modifier keys a key press, click or drag can be made with, each valued at its virtual key code; <see cref="ModifierFlags.Of"/> gives its flag in an event.</summary>
    internal enum ModifierKey : ushort
    {
        Command = 55,
        Shift = 56,
        Option = 58,
        Control = 59,
    }

    internal static class ModifierFlags
    {
        public static ulong Of(ModifierKey key) => key switch
        {
            ModifierKey.Shift => 0x20000,
            ModifierKey.Control => 0x40000,
            ModifierKey.Option => 0x80000,
            _ => 0x100000,
        };
    }

    /// <summary>The values of AppKit's <c>NSEventType</c> the bridge posts.</summary>
    internal enum MouseEventType : ulong
    {
        LeftMouseDown = 1,
        LeftMouseUp = 2,
        LeftMouseDragged = 6,
    }
}
