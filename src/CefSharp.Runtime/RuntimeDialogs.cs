using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class FileChoice(nint pointer) : RuntimeContinuation(pointer), IFileDialogCallback
    {
        public void Continue(List<string> paths) => Complete(p =>
        {
            using var list = new CefStringContainer(CefStringContainerKind.List);
            foreach (string path in paths) { list.Append(path); }
            ((cef_file_dialog_callback_t*)p)->cont_fn(p, list.Handle);
        });
        public void Cancel() => Complete(p => ((cef_file_dialog_callback_t*)p)->cancel_fn(p));

        internal static List<string> ReadList(nint list)
        {
            var values = new List<string>();
            if (list == 0) { return values; }
            nuint count = NativeMethods.cef_string_list_size(list);
            for (nuint i = 0; i < count; i++)
            {
                cef_string_utf16_t item = default;
                if (NativeMethods.cef_string_list_value(list, i, (nint)(&item)) != 0)
                    values.Add(CefStrings.TakeOutput(&item));
            }
            return values;
        }
    }

    internal sealed unsafe class ScriptChoice(nint pointer) : RuntimeContinuation(pointer), IJsDialogCallback
    {
        public void Continue(bool success) => Continue(success, string.Empty);
        public void Continue(bool success, string input) => Complete(p =>
        {
            fixed (char* buffer = input)
            {
                var text = CefStrings.Borrow(buffer, input?.Length ?? 0);
                ((cef_jsdialog_callback_t*)p)->cont_fn(p, success ? 1 : 0, (nint)(&text));
            }
        });
    }

    internal sealed unsafe class MediaChoice(nint pointer) : RuntimeContinuation(pointer), IMediaAccessCallback
    {
        public void Continue(MediaAccessPermissionType permissions) =>
            Complete(p => ((cef_media_access_callback_t*)p)->cont_fn(p, (uint)permissions));
        public void Cancel() => Complete(p => ((cef_media_access_callback_t*)p)->cancel_fn(p));
    }

    internal sealed unsafe class PromptChoice(nint pointer) : RuntimeContinuation(pointer), IPermissionPromptCallback
    {
        public void Continue(PermissionRequestResult result) =>
            Complete(p => ((cef_permission_prompt_callback_t*)p)->cont_fn(p, (cef_permission_request_result_t)result));
    }

    internal sealed partial class RuntimeBrowserHost
    {
        private delegate void FileResult(nint self, nint paths);
        private static readonly FileResult Dismissed = (self, paths) =>
            CefCallbackObject.Invoke<IRunFileDialogCallback, int>(self, "file selection", 0, result =>
            {
                result.OnFileDialogDismissed(FileChoice.ReadList(paths));
                return 0;
            }, 0);

        public unsafe void RunFileDialog(CefFileDialogMode mode, string title, string defaultFilePath,
            IList<string> acceptFilters, IRunFileDialogCallback callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            Read((host, self) =>
            {
                using var filters = new CefStringContainer(CefStringContainerKind.List);
                if (acceptFilters != null)
                    foreach (string filter in acceptFilters) { filters.Append(filter); }
                fixed (char* caption = title, initial = defaultFilePath)
                {
                    var label = CefStrings.Borrow(caption, title?.Length ?? 0);
                    var path = CefStrings.Borrow(initial, defaultFilePath?.Length ?? 0);
                    nint result = CefCallbackObject.Create<cef_run_file_dialog_callback_t>(callback);
                    ((cef_run_file_dialog_callback_t*)result)->on_file_dialog_dismissed = Marshal.GetFunctionPointerForDelegate(Dismissed);
                    host->run_file_dialog_fn(self, (cef_file_dialog_mode_t)mode, (nint)(&label), (nint)(&path), filters.Handle, result);
                }
                return 0;
            });
        }
    }

    public sealed partial class ManagedCefBrowserAdapter
    {
        private static unsafe string Text(nint value) => CefStrings.Read((cef_string_utf16_t*)value);

        private static int DispatchInteraction(nint self, nint browser, string name,
            Func<IWebBrowser, RuntimeBrowser, bool> dispatch, RuntimeContinuation? continuation = null)
        {
            using var owned = CefReference.Take(browser);
            int handled = CefCallbackObject.Invoke<Interaction, int>(self, name, browser, state =>
            {
                var adapter = state.Adapter;
                return !adapter.IsDisposed && adapter.FindBrowser(browser) is RuntimeBrowser target &&
                    dispatch(adapter.Control, target) ? 1 : 0;
            }, 0);
            if (handled == 0) { continuation?.Dispose(); }
            return handled;
        }

        private unsafe nint CreateDialogHandler()
        {
            if (IsDisposed || control.DialogHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_dialog_handler_t>(new Interaction(this));
            var handler = (cef_dialog_handler_t*)self;
            handler->on_file_dialog = Marshal.GetFunctionPointerForDelegate(FileDialog);
            return self;
        }

        private unsafe nint CreateJsDialogHandler()
        {
            if (IsDisposed || control.JsDialogHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_jsdialog_handler_t>(new Interaction(this));
            var handler = (cef_jsdialog_handler_t*)self;
            handler->on_jsdialog = Marshal.GetFunctionPointerForDelegate(ScriptDialog);
            handler->on_before_unload_dialog = Marshal.GetFunctionPointerForDelegate(BeforeUnload);
            handler->on_reset_dialog_state = Marshal.GetFunctionPointerForDelegate(ResetDialog);
            handler->on_dialog_closed = Marshal.GetFunctionPointerForDelegate(CloseDialog);
            return self;
        }

        private unsafe nint CreatePermissionHandler()
        {
            if (IsDisposed || control.PermissionHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_permission_handler_t>(new Interaction(this));
            var handler = (cef_permission_handler_t*)self;
            handler->on_request_media_access_permission = Marshal.GetFunctionPointerForDelegate(MediaRequest);
            handler->on_show_permission_prompt = Marshal.GetFunctionPointerForDelegate(PermissionPrompt);
            handler->on_dismiss_permission_prompt = Marshal.GetFunctionPointerForDelegate(DismissPrompt);
            return self;
        }

        private delegate int FileEvent(nint self, nint browser, int mode, nint title, nint path, nint filters,
            nint extensions, nint descriptions, nint callback);
        private static readonly FileEvent FileDialog = (self, browser, mode, title, path, filters, extensions, descriptions, callback) =>
        {
            var choice = new FileChoice(callback);
            return DispatchInteraction(self, browser, "file dialog", (view, target) =>
                view.DialogHandler?.OnFileDialog(view, target, (CefFileDialogMode)mode, Text(title), Text(path),
                    FileChoice.ReadList(filters), FileChoice.ReadList(extensions), FileChoice.ReadList(descriptions), choice) == true, choice);
        };

        private delegate int ScriptEvent(nint self, nint browser, nint origin, int type, nint message, nint prompt, nint callback, nint suppress);
        private static readonly ScriptEvent ScriptDialog = (self, browser, origin, type, message, prompt, callback, suppress) =>
        {
            var choice = new ScriptChoice(callback);
            return DispatchInteraction(self, browser, "script dialog", (view, target) =>
            {
                bool hide = Marshal.ReadInt32(suppress) != 0;
                bool handled = view.JsDialogHandler?.OnJSDialog(view, target, Text(origin), (CefJsDialogType)type,
                    Text(message), Text(prompt), choice, ref hide) == true;
                Marshal.WriteInt32(suppress, hide ? 1 : 0);
                return handled;
            }, choice);
        };
        private delegate int UnloadEvent(nint self, nint browser, nint message, int reload, nint callback);
        private static readonly UnloadEvent BeforeUnload = (self, browser, message, reload, callback) =>
        {
            var choice = new ScriptChoice(callback);
            return DispatchInteraction(self, browser, "before unload", (view, target) =>
                view.JsDialogHandler?.OnBeforeUnloadDialog(view, target, Text(message), reload != 0, choice) == true, choice);
        };

        private delegate void BrowserEvent(nint self, nint browser);
        private static readonly BrowserEvent ResetDialog = (self, browser) => DispatchInteraction(self, browser,
            "reset dialog", (view, target) => { view.JsDialogHandler?.OnResetDialogState(view, target); return false; });
        private static readonly BrowserEvent CloseDialog = (self, browser) => DispatchInteraction(self, browser,
            "dialog closed", (view, target) => { view.JsDialogHandler?.OnDialogClosed(view, target); return false; });

        private delegate int MediaEvent(nint self, nint browser, nint frame, nint origin, uint permissions, nint callback);
        private static readonly MediaEvent MediaRequest = (self, browser, frame, origin, permissions, callback) =>
        {
            using var source = CefReference.Take(frame);
            var choice = new MediaChoice(callback);
            return DispatchInteraction(self, browser, "media permission", (view, target) =>
            {
                using var current = new RuntimeFrame(target, CefReference.Retain(frame));
                return view.PermissionHandler?.OnRequestMediaAccessPermission(view, target, current, Text(origin),
                    (MediaAccessPermissionType)permissions, choice) == true;
            }, choice);
        };

        private delegate int PermissionEvent(nint self, nint browser, ulong id, nint origin, uint permissions, nint callback);
        private static readonly PermissionEvent PermissionPrompt = (self, browser, id, origin, permissions, callback) =>
        {
            var choice = new PromptChoice(callback);
            return DispatchInteraction(self, browser, "permission prompt", (view, target) =>
                view.PermissionHandler?.OnShowPermissionPrompt(view, target, id, Text(origin),
                    (PermissionRequestType)permissions, choice) == true, choice);
        };

        private delegate void DismissEvent(nint self, nint browser, ulong id, int result);
        private static readonly DismissEvent DismissPrompt = (self, browser, id, result) =>
            DispatchInteraction(self, browser, "dismiss permission", (view, target) =>
            {
                view.PermissionHandler?.OnDismissPermissionPrompt(view, target, id, (PermissionRequestResult)result);
                return false;
            });
    }
}
