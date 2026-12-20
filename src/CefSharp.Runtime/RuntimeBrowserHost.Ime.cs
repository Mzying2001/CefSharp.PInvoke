#if CEF_WINDOWS
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    internal sealed partial class RuntimeBrowserHost
    {
        // WPF can restore keyboard focus while its HWND is still in the background.
        // When that window comes forward Windows may only send WM_NCACTIVATE, leaving
        // Pinyin without a fresh WM_IME_SETCONTEXT until the user switches away and back.
        private nint pendingImeWindow;
        private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
        private static readonly WindowProc OnImeActivation = ActivateIme;

        private void TrackImeFocus(bool focus)
        {
            var id = (nuint)browser.Identifier;
            if (pendingImeWindow != 0)
            {
                RemoveWindowSubclass(pendingImeWindow, OnImeActivation, id);
                pendingImeWindow = 0;
            }

            // GetFocus is local to the calling input queue. Never subclass another
            // control or a foreground window that already received normal activation.
            var window = focus ? GetFocus() : 0;
            if (window != 0 && window != GetForegroundWindow() && window == GetWindowHandle() &&
                SetWindowSubclass(window, OnImeActivation, id, 0))
            {
                pendingImeWindow = window;
            }
        }

        private static nint ActivateIme(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            const uint wmNcActivate = 0x86, wmNcDestroy = 0x82, wmKillFocus = 8;
            bool activating = message == wmNcActivate && wParam != 0 && window == GetForegroundWindow();
            if (!activating && message != wmNcDestroy && message != wmKillFocus)
            {
                return DefSubclassProc(window, message, wParam, lParam);
            }

            // Unhook before forwarding. Activation and IME changes can reenter the window.
            RemoveWindowSubclass(window, OnImeActivation, id);
            var result = DefSubclassProc(window, message, wParam, lParam);
            if (RuntimeBrowser.Find((int)id)?.GetHost() is RuntimeBrowserHost host && host.pendingImeWindow == window)
            {
                host.pendingImeWindow = 0;
                if (activating && window == GetFocus() && window == GetForegroundWindow())
                {
                    RestoreImeContext(window);
                }
            }
            return result;
        }

        private static void RestoreImeContext(nint window)
        {
            if ((GetKeyboardLayout(0) & 0x3ff) != 4) { return; } // LANG_CHINESE

            // Do not interrupt an existing composition or enable a disabled IME.
            var current = ImmGetContext(window);
            if (current == 0) { return; }
            const uint compositionString = 8; // GCS_COMPSTR
            int length = ImmGetCompositionStringW(current, compositionString, 0, 0);
            ImmReleaseContext(window, current);
            const int noData = -1; // IMM_ERROR_NODATA
            if (length != 0 && length != noData) { return; }

            var context = ImmAssociateContext(window, 0);
            if (context != 0) { ImmAssociateContext(window, context); }
        }

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(nint window, WindowProc callback, nuint id, nuint data);
        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(nint window, WindowProc callback, nuint id);
        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
        [DllImport("user32.dll")]
        private static extern nint GetFocus();
        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();
        [DllImport("imm32.dll")]
        private static extern nint ImmGetContext(nint window);
        [DllImport("imm32.dll")]
        private static extern bool ImmReleaseContext(nint window, nint context);
        [DllImport("imm32.dll", ExactSpelling = true)]
        private static extern int ImmGetCompositionStringW(nint context, uint index, nint buffer, uint size);
        [DllImport("imm32.dll")]
        private static extern nint ImmAssociateContext(nint window, nint context);
    }
}
#endif
