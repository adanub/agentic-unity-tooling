using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Adanub.UnityMcp.Editor.MacOS
{
    /// <summary>
    /// The keys of the current keyboard layout and the characters each types, read with
    /// <c>UCKeyTranslate</c> from the layout's Unicode key layout data, so a character is posted
    /// with the key and modifiers a person types it with. Read on the main thread only: the Text
    /// Input Sources calls are main-thread-only.
    /// </summary>
    internal sealed class KeyboardLayout
    {
        private const string HIToolbox = "/System/Library/Frameworks/Carbon.framework/Frameworks/HIToolbox.framework/HIToolbox";
        private const string CoreServices = "/System/Library/Frameworks/CoreServices.framework/CoreServices";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string LibSystemPath = "/usr/lib/libSystem.dylib";
        private const int DefaultSymbolSearch = -2;
        private const ushort KeyActionDown = 0;
        private const ushort VirtualKeyCount = 128;

        // UCKeyTranslate takes the Carbon modifier bits shifted right by 8: shiftKey and optionKey.
        private const uint ShiftState = 0x02;
        private const uint OptionState = 0x08;

        // Tried in this order, so a character a key types with fewer modifiers is typed so.
        private static readonly (uint State, ModifierKey[] Keys)[] ModifierStates =
        {
            (0, Array.Empty<ModifierKey>()),
            (ShiftState, new[] { ModifierKey.Shift }),
            (OptionState, new[] { ModifierKey.Option }),
            (ShiftState | OptionState, new[] { ModifierKey.Shift, ModifierKey.Option }),
        };

        [DllImport(HIToolbox)] private static extern IntPtr TISCopyCurrentKeyboardLayoutInputSource();
        [DllImport(HIToolbox)] private static extern IntPtr TISGetInputSourceProperty(IntPtr inputSource, IntPtr propertyKey);
        [DllImport(HIToolbox)] private static extern byte LMGetKbdType();
        [DllImport(CoreFoundation)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr instance);
        [DllImport(LibSystemPath)] private static extern IntPtr dlsym(IntPtr handle, string symbol);

        // UniChar text is UTF-16: without CharSet.Unicode a char[] is marshalled as one-byte ANSI.
        [DllImport(CoreServices, CharSet = CharSet.Unicode)]
        private static extern int UCKeyTranslate(IntPtr keyLayout, ushort virtualKeyCode, ushort keyAction, uint modifierKeyState, uint keyboardType,
            uint keyTranslateOptions, ref uint deadKeyState, nuint maxStringLength, out nuint actualStringLength, char[] unicodeString);

        private readonly IntPtr _inputSource;
        private readonly IntPtr _keyLayout;
        private readonly uint _keyboardType;
        private readonly Dictionary<char, (ushort KeyCode, ModifierKey[] Modifiers)> _keyOfCharacter = new();

        public readonly struct TypedKey
        {
            public readonly ushort KeyCode;
            public readonly ModifierKey[] Modifiers;

            public TypedKey(ushort keyCode, ModifierKey[] modifiers)
            {
                KeyCode = keyCode;
                Modifiers = modifiers;
            }
        }

        private KeyboardLayout(IntPtr inputSource, IntPtr keyLayout)
        {
            _inputSource = inputSource;
            _keyLayout = keyLayout;
            _keyboardType = LMGetKbdType();
            for (var stateIndex = 0; stateIndex < ModifierStates.Length; stateIndex++)
            {
                var (state, modifiers) = ModifierStates[stateIndex];
                for (ushort keyCode = 0; keyCode < VirtualKeyCount; keyCode++)
                {
                    var typed = Characters(keyCode, state);
                    if (typed is { Length: 1 } && !char.IsControl(typed[0]) && !_keyOfCharacter.ContainsKey(typed[0]))
                        _keyOfCharacter[typed[0]] = (keyCode, modifiers);
                }
            }
        }

        /// <summary>The current layout, or null with <paramref name="refusal"/> saying why it cannot be read.</summary>
        public static KeyboardLayout Current(out string refusal)
        {
            refusal = null;
            var inputSource = TISCopyCurrentKeyboardLayoutInputSource();
            if (inputSource == IntPtr.Zero)
            {
                refusal = "macOS reports no current keyboard layout.";
                return null;
            }
            var propertyKey = dlsym((IntPtr)DefaultSymbolSearch, "kTISPropertyUnicodeKeyLayoutData");
            var layoutData = propertyKey == IntPtr.Zero ? IntPtr.Zero : TISGetInputSourceProperty(inputSource, Marshal.ReadIntPtr(propertyKey));
            if (layoutData == IntPtr.Zero)
            {
                CFRelease(inputSource);
                refusal = "The current keyboard layout has no Unicode key layout data to find a character's key in.";
                return null;
            }
            return new KeyboardLayout(inputSource, CFDataGetBytePtr(layoutData));
        }

        /// <summary>Releases the layout's input source, which holds the key layout data this reads.</summary>
        public void Release() => CFRelease(_inputSource);

        /// <summary>The key, and the Shift or Option, that types <paramref name="character"/>, when one key does.</summary>
        public bool TryFindKey(char character, out TypedKey key)
        {
            var found = _keyOfCharacter.TryGetValue(character, out var entry);
            key = found ? new TypedKey(entry.KeyCode, entry.Modifiers) : default;
            return found;
        }

        /// <summary>
        /// What <paramref name="keyCode"/> types with the Shift and Option among <paramref name="modifiers"/>,
        /// which is what AppKit puts in a key event made with Command or Control too; empty for a dead key.
        /// </summary>
        public string CharactersOf(ushort keyCode, IReadOnlyList<ModifierKey> modifiers)
        {
            uint state = 0;
            for (var index = 0; index < modifiers.Count; index++)
            {
                if (modifiers[index] == ModifierKey.Shift) state |= ShiftState;
                if (modifiers[index] == ModifierKey.Option) state |= OptionState;
            }
            return Characters(keyCode, state) ?? "";
        }

        private string Characters(ushort keyCode, uint modifierState)
        {
            uint deadKeyState = 0;
            var buffer = new char[4];
            var status = UCKeyTranslate(_keyLayout, keyCode, KeyActionDown, modifierState, _keyboardType, 0, ref deadKeyState, (nuint)buffer.Length,
                out var length, buffer);
            // A dead key types nothing itself: it waits for the next key.
            return status != 0 || deadKeyState != 0 ? null : new string(buffer, 0, (int)length);
        }
    }
}
