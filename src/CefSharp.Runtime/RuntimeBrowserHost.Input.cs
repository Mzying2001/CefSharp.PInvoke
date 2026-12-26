using Range = CefSharp.Structs.Range;
using Backend.Cef.Interop;
using CefSharp.Structs;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    internal sealed unsafe partial class RuntimeBrowserHost
    {
        public void SendKeyEvent(KeyEvent value) => Queue((host, self) =>
        {
            var key = new cef_key_event_t
            {
                size = (nuint)sizeof(cef_key_event_t),
                type = (cef_key_event_type_t)value.Type,
                modifiers = (uint)value.Modifiers,
                windows_key_code = value.WindowsKeyCode,
                native_key_code = value.NativeKeyCode,
#if !CEF_WINDOWS
                character = value.Type == KeyEventType.Char ? unchecked((ushort)value.WindowsKeyCode) : (ushort)0,
                unmodified_character = value.Type == KeyEventType.Char ? unchecked((ushort)value.WindowsKeyCode) : (ushort)0,
#endif
                is_system_key = value.IsSystemKey ? 1 : 0,
                focus_on_editable_field = value.FocusOnEditableField ? 1 : 0
            };
            host->send_key_event_fn(self, (nint)(&key));
        });

        public void SendKeyEvent(int message, int wParam, int lParam)
        {
            const int keyDown = 0x100, keyUp = 0x101, sysDown = 0x104, sysUp = 0x105, sysChar = 0x106;
            var type = message switch
            {
                keyDown or sysDown => KeyEventType.RawKeyDown,
                keyUp or sysUp => KeyEventType.KeyUp,
                0x102 or sysChar => KeyEventType.Char,
#if CEF_WINDOWS
                _ => KeyEventType.Char
#else
                _ => throw new System.PlatformNotSupportedException("Unsupported keyboard message.")
#endif
            };
#if CEF_WINDOWS
            // Sample the input queue and layout on the window thread before dispatching to CEF.
            int native = lParam;
            var flags = KeyboardModifiers(wParam, (lParam & (1 << 24)) != 0);
            if (type == KeyEventType.Char && (flags & CefEventFlags.AltDown) != 0)
            {
                short scan = VkKeyScanExW((char)wParam, GetKeyboardLayout(0));
                if ((scan & 0x600) == 0x600)
                {
                    flags = (flags & ~(CefEventFlags.ControlDown | CefEventFlags.AltDown)) | CefEventFlags.AltGrDown;
                }
            }
#else
            // Only the message and its context bit are portable. The Win32 scan code
            // and repeat count are not a native XKB or macOS virtual key code.
            var flags = (lParam & (1 << 29)) != 0 ? CefEventFlags.AltDown : CefEventFlags.None;
            const int native = 0;
#endif
            SendKeyEvent(new KeyEvent
            {
                Type = type, WindowsKeyCode = wParam, NativeKeyCode = native, Modifiers = flags,
                IsSystemKey = message is sysDown or sysUp or sysChar
            });
        }

#if CEF_WINDOWS
        private static CefEventFlags KeyboardModifiers(int key, bool extended)
        {
            const int shift = 0x10, control = 0x11, alt = 0x12, caps = 0x14, numLock = 0x90;
            const int leftWin = 0x5b, rightWin = 0x5c, leftShift = 0xa0;
            var flags = CefEventFlags.None;
            if (GetKeyState(shift) < 0) { flags |= CefEventFlags.ShiftDown; }
            if (GetKeyState(control) < 0) { flags |= CefEventFlags.ControlDown; }
            if (GetKeyState(alt) < 0) { flags |= CefEventFlags.AltDown; }
            if ((GetKeyState(caps) & 1) != 0) { flags |= CefEventFlags.CapsLockOn; }
            if ((GetKeyState(numLock) & 1) != 0) { flags |= CefEventFlags.NumLockOn; }

            if (key is shift or control or alt)
            {
                int left = leftShift + (key - shift) * 2;
                if (GetKeyState(left) < 0) { flags |= CefEventFlags.IsLeft; }
                else if (GetKeyState(left + 1) < 0) { flags |= CefEventFlags.IsRight; }
            }
            return flags | (key switch
            {
                leftWin => CefEventFlags.IsLeft,
                rightWin => CefEventFlags.IsRight,
                0x0d when extended => CefEventFlags.IsKeyPad,
                >= 0x21 and <= 0x28 or 0x2d or 0x2e when !extended => CefEventFlags.IsKeyPad,
                0x0c or numLock or >= 0x60 and <= 0x6b or >= 0x6d and <= 0x6f => CefEventFlags.IsKeyPad,
                _ => CefEventFlags.None
            });
        }

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int virtualKey);
        [DllImport("user32.dll")]
        private static extern nint GetKeyboardLayout(uint threadId);
        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern short VkKeyScanExW(char character, nint keyboardLayout);

#endif
        private static cef_range_t NativeRange(Range? range) => range is Range value
            ? new cef_range_t { from = unchecked((uint)value.From), to = unchecked((uint)value.To) }
            : default;

        public void ImeSetComposition(string text, CompositionUnderline[] underlines, Range? replacementRange, Range? selectionRange)
        {
            var lines = new cef_composition_underline_t[underlines?.Length ?? 0];
            for (int i = 0; i < lines.Length; i++)
            {
                var line = underlines![i];
                lines[i] = new cef_composition_underline_t
                {
                    size = (nuint)sizeof(cef_composition_underline_t),
                    range = NativeRange(line.Range), color = line.Color, background_color = line.BackgroundColor,
                    thick = line.Thick ? 1 : 0, style = (cef_composition_underline_style_t)line.Style
                };
            }
            Queue((host, self) =>
            {
                var replacement = NativeRange(replacementRange);
                var selection = NativeRange(selectionRange);
                fixed (char* buffer = text)
                fixed (cef_composition_underline_t* entries = lines)
                {
                    var value = CefStrings.Borrow(buffer, text?.Length ?? 0);
                    host->ime_set_composition_fn(self, (nint)(&value), (nuint)lines.Length, (nint)entries,
                        (nint)(&replacement), (nint)(&selection));
                }
            });
        }

        public void ImeCommitText(string text, Range? replacementRange, int relativeCursorPos) => Queue((host, self) =>
        {
            var replacement = NativeRange(replacementRange);
            fixed (char* buffer = text)
            {
                var value = CefStrings.Borrow(buffer, text?.Length ?? 0);
                host->ime_commit_text_fn(self, (nint)(&value), (nint)(&replacement), relativeCursorPos);
            }
        });

        public void ImeFinishComposingText(bool keepSelection) =>
            Queue((host, self) => host->ime_finish_composing_text_fn(self, keepSelection ? 1 : 0));

        public void ImeCancelComposition() => Queue((host, self) => host->ime_cancel_composition_fn(self));
    }
}
