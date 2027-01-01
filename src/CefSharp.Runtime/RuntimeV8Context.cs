using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using CefSharp.RenderProcess;
using System;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeV8Context(nint borrowed) : IV8Context
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private nint context = borrowed;

        internal static int Run(IRenderProcessHandler? handler) =>
            handler == null ? CefProcess.ExecuteProcess(helper: true) :
            CefProcess.ExecuteProcess(helper: true, initialized: handler.OnWebKitInitialized,
                contextChanged: (browser, frame, native, created) =>
                {
                    using var owner = new RequestBrowserView(browser);
                    using var target = new RuntimeFrame(owner, CefReference.Retain(frame));
                    var wrapper = new RuntimeV8Context(native);
                    try
                    {
                        if (created) handler.OnContextCreated(owner, target, wrapper);
                        else handler.OnContextReleased(owner, target, wrapper);
                    }
                    finally { wrapper.context = 0; }
                });

        public bool Execute(string code, string scriptUrl, int startLine, out V8Exception? exception)
        {
            exception = null;
            if (thread != Environment.CurrentManagedThreadId || context == 0) return false;
            var native = (cef_v8_context_t*)context;
            if (native->is_valid_fn(context) == 0) return false;
            nint result = 0, error = 0;
            try
            {
                fixed (char* script = code, resource = scriptUrl)
                {
                    var text = CefStrings.Borrow(script, code?.Length ?? 0);
                    var url = CefStrings.Borrow(resource, scriptUrl?.Length ?? 0);
                    if (native->eval_fn(context, (nint)(&text), (nint)(&url), startLine,
                        (nint)(&result), (nint)(&error)) != 0) return true;
                }
                if (error != 0)
                {
                    var ex = (cef_v8_exception_t*)error;
                    exception = new V8Exception(ex->get_end_column_fn(error), ex->get_end_position_fn(error),
                        ex->get_line_number_fn(error), CefStrings.TakeUserFree(ex->get_message_fn(error)),
                        CefStrings.TakeUserFree(ex->get_script_resource_name_fn(error)),
                        CefStrings.TakeUserFree(ex->get_source_line_fn(error)),
                        ex->get_start_column_fn(error), ex->get_start_position_fn(error));
                }
                return false;
            }
            finally
            {
                if (error != 0) CefReference.Release(error);
                if (result != 0) CefReference.Release(result);
            }
        }
    }
}
