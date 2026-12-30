using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeFrame(IBrowser browser, CefReference owned) : IFrame
    {
        private CefReference? reference = owned;

        public bool IsDisposed => Volatile.Read(ref reference) == null;
        public bool IsValid => Read((frame, self) => frame->is_valid_fn(self) != 0);
        public bool IsMain => Read((frame, self) => frame->is_main_fn(self) != 0);
        public bool IsFocused => Valid((frame, self) => frame->is_focused_fn(self) != 0);
        public string Name => Valid((frame, self) => CefStrings.TakeUserFree(frame->get_name_fn(self)) ?? string.Empty);
        public string Identifier => Read((frame, self) => CefStrings.TakeUserFree(frame->get_identifier_fn(self)) ?? string.Empty);
        public string Url => Valid((frame, self) => CefStrings.TakeUserFree(frame->get_url_fn(self)) ?? string.Empty);
        public IBrowser Browser => Valid((_, _) => browser);
        public IFrame? Parent => Valid((frame, self) =>
        {
            nint parent = frame->get_parent_fn(self);
            return parent == 0 ? null : new RuntimeFrame(browser, CefReference.Take(parent));
        });

        public void LoadUrl(string url)
        {
            if (!IsValid) { throw InvalidFrame(); }
            if (url == null) { throw new ArgumentNullException(nameof(url)); }
            if (browser is RuntimeBrowser runtime)
            {
                LoadUrl(runtime, url);
                return;
            }
            using var frame = new CefFrame((reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame))).Use(CefReference.Retain));
            frame.Load(url);
        }

        private void LoadUrl(RuntimeBrowser runtime, string url)
        {
            var source = reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame));
            var frame = new CefFrame(source.Use(CefReference.Retain));
            try
            {
                Cef.Observe(runtime.Post(() => frame.Load(url)).ContinueWith(task =>
                {
                    frame.Dispose();
                    task.GetAwaiter().GetResult();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        public void Dispose() => Interlocked.Exchange(ref reference, null)?.Dispose();
        public void Undo() => Valid((frame, self) => { frame->undo_fn(self); return 0; });
        public void Redo() => Valid((frame, self) => { frame->redo_fn(self); return 0; });
        public void Cut() => Valid((frame, self) => { frame->cut_fn(self); return 0; });
        public void Copy() => Valid((frame, self) => { frame->copy_fn(self); return 0; });
        public void Paste() => Valid((frame, self) => { frame->paste_fn(self); return 0; });
        public void Delete() => Valid((frame, self) => { frame->del_fn(self); return 0; });
        public void SelectAll() => Valid((frame, self) => { frame->select_all_fn(self); return 0; });
        public void ViewSource()
        {
            if (OperatingSystem.IsMacOS()) { GetSource(new SourceWindow()); }
            else { Valid((frame, self) => { frame->view_source_fn(self); return 0; }); }
        }

        private sealed class SourceWindow : IStringVisitor
        {
            public void Visit(string str) => MacMessageLoop.ShowSource(str, str.Length);
            public void Dispose() { }
        }

        public void GetSource(IStringVisitor visitor) => Visit(visitor, true);
        public Task<string> GetSourceAsync() => ReadString(true);
        public void GetText(IStringVisitor visitor) => Visit(visitor, false);
        public Task<string> GetTextAsync() => ReadString(false);

        private sealed class Result : IStringVisitor
        {
            internal readonly TaskCompletionSource<string> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Visit(string str) => Completion.TrySetResult(str);
            public void Dispose() => Completion.TrySetCanceled();
        }

        private Task<string> ReadString(bool source)
        {
            var result = new Result();
            Visit(result, source);
            return result.Completion.Task;
        }

        private delegate void VisitCallback(nint self, nint value);
        private static readonly VisitCallback Receive = (self, value) =>
            CefCallbackObject.Invoke<IStringVisitor, int>(self, "string visitor", self, visitor =>
            {
                visitor.Visit(CefStrings.Read((cef_string_utf16_t*)value) ?? string.Empty);
                return 0;
            }, 0);

        private void Visit(IStringVisitor visitor, bool source)
        {
            ArgumentNullException.ThrowIfNull(visitor);
            Valid((frame, self) =>
            {
                nint callback = CefCallbackObject.Create<cef_string_visitor_t>(visitor);
                ((cef_string_visitor_t*)callback)->visit = Marshal.GetFunctionPointerForDelegate(Receive);
                if (source) { frame->get_source_fn(self, callback); }
                else { frame->get_text_fn(self, callback); }
                return 0;
            });
        }

        public void LoadRequest(IRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            var input = request.UnWrap() as Request ?? throw new ArgumentException("Expected a CEF request.", nameof(request));
            Valid((frame, self) => { frame->load_request_fn(self, input.Transfer()); return 0; });
        }

        public void ExecuteJavaScriptAsync(string code, string scriptUrl, int startLine) =>
            Valid((frame, self) =>
            {
                MessageHeaders.WithString(code, script => MessageHeaders.WithString(scriptUrl,
                    url => frame->execute_java_script_fn(self, script, url, startLine)));
                return 0;
            });

        public Task<JavascriptResponse> EvaluateScriptAsync(string script, string scriptUrl, int startLine,
            TimeSpan? timeout, bool useImmediatelyInvokedFuncExpression)
        {
            var runtime = browser as RuntimeBrowser ?? RuntimeBrowser.Find(browser.Identifier) ??
                throw new InvalidOperationException("The browser is no longer active.");
            var source = reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame));
            var frame = source.Use(pointer =>
            {
                if (((cef_frame_t*)pointer)->is_valid_fn(pointer) == 0)
                {
                    throw InvalidFrame();
                }
                return new CefFrame(CefReference.Retain(pointer));
            });
            return RuntimeScriptResponse.MapAsync(runtime.EvaluateAsync(frame, script ?? string.Empty, scriptUrl ?? string.Empty, startLine,
                timeout, useImmediatelyInvokedFuncExpression));
        }

        public IRequest CreateRequest(bool initializePostData)
        {
            var request = new Request();
            if (initializePostData) { request.InitializePostData(); }
            return request;
        }
        public IUrlRequest CreateUrlRequest(IRequest request, IUrlRequestClient client) =>
            Read((frame, self) => new UrlRequest(request, client, null, self));

        private static Exception InvalidFrame() =>
            new Exception("The underlying frame is no longer valid - please check the IsValid property before calling!");

        private T Valid<T>(FrameRead<T> read) => Read((frame, self) =>
            frame->is_valid_fn(self) != 0 ? read(frame, self) : throw InvalidFrame());

        private delegate T FrameRead<T>(cef_frame_t* frame, nint self);
        private T Read<T>(FrameRead<T> read) => (reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame)))
            .Use(pointer => read((cef_frame_t*)pointer, pointer));
    }

    internal static class RuntimeScriptResponse
    {
        internal static async Task<JavascriptResponse> MapAsync(Task<ScriptEvaluation> operation)
        {
            var response = await operation.ConfigureAwait(false);
            return new JavascriptResponse { Success = response.Success, Message = response.Message, Result = response.Result };
        }
    }
}
