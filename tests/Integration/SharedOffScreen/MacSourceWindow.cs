using System;
using System.Runtime.InteropServices;

namespace SharedOffScreen
{
    // Read AppKit's live window hierarchy without adding a test API to the native bridge.
    internal static class MacSourceWindow
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";

        [DllImport(ObjC, EntryPoint = "objc_getClass")]
        private static extern nint Class(string name);
        [DllImport(ObjC, EntryPoint = "sel_registerName")]
        private static extern nint Selector(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern nint Read(nint receiver, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern nint Item(nint receiver, nint selector, nint index);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern byte Flag(nint receiver, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern void Close(nint receiver, nint selector);

        internal static bool CheckAndClose(string expected)
        {
            nint application = Read(Class("NSApplication"), Selector("sharedApplication"));
            nint windows = Read(application, Selector("windows"));
            nint count = Read(windows, Selector("count"));
            for (nint i = 0; i < count; i++)
            {
                nint window = Item(windows, Selector("objectAtIndex:"), i);
                if (Read(window, Selector("class")) != Class("CefSharpSourceWindow") ||
                    Flag(window, Selector("isVisible")) == 0) continue;
                nint scroll = Read(window, Selector("contentView"));
                nint view = Read(scroll, Selector("documentView"));
                nint text = Read(view, Selector("string"));
                if (Flag(view, Selector("isEditable")) != 0 ||
                    Marshal.PtrToStringUTF8(Read(text, Selector("UTF8String"))) != expected)
                    throw new InvalidOperationException("Unexpected AppKit source text or editing state");
                Close(window, Selector("close"));
                return true;
            }
            return false;
        }
    }
}
