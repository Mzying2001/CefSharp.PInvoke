using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeFrame(IBrowser browser, CefReference owned) : IFrame
    {
        private CefReference? reference = owned;

        public bool IsDisposed => Volatile.Read(ref reference) == null;
        public bool IsValid => !IsDisposed && Read((frame, self) => frame->is_valid_fn(self) != 0);
        public bool IsMain => Read((frame, self) => frame->is_main_fn(self) != 0);
        public bool IsFocused => Read((frame, self) => frame->is_focused_fn(self) != 0);
        public string Name => Read((frame, self) => CefStrings.TakeUserFree(frame->get_name_fn(self)) ?? string.Empty);
        public string Identifier => Read((frame, self) => CefStrings.TakeUserFree(frame->get_identifier_fn(self)) ?? string.Empty);
        public string Url => Read((frame, self) => CefStrings.TakeUserFree(frame->get_url_fn(self)) ?? string.Empty);
        public IBrowser Browser => browser;
        public IFrame? Parent => Read((frame, self) =>
        {
            nint parent = frame->get_parent_fn(self);
            return parent == 0 ? null : new RuntimeFrame(browser, CefReference.Take(parent));
        });

        public void LoadUrl(string url)
        {
            if (url == null) { throw new ArgumentNullException(nameof(url)); }
#if !PORTABLE_OFFSCREEN
            if (browser is RuntimeBrowser runtime)
            {
                LoadUrl(runtime, url);
                return;
            }
#endif
            using var frame = new CefFrame((reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame))).Use(CefReference.Retain));
            frame.Load(url);
        }

#if !PORTABLE_OFFSCREEN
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
#endif

        public void Dispose() => Interlocked.Exchange(ref reference, null)?.Dispose();
        public void Undo() => throw new NotSupportedException();
        public void Redo() => throw new NotSupportedException();
        public void Cut() => throw new NotSupportedException();
        public void Copy() => throw new NotSupportedException();
        public void Paste() => throw new NotSupportedException();
        public void Delete() => throw new NotSupportedException();
        public void SelectAll() => throw new NotSupportedException();
        public void ViewSource() => throw new NotSupportedException();
        public void GetSource(IStringVisitor visitor) => throw new NotSupportedException();
        public Task<string> GetSourceAsync() => throw new NotSupportedException();
        public void GetText(IStringVisitor visitor) => throw new NotSupportedException();
        public Task<string> GetTextAsync() => throw new NotSupportedException();
        public void LoadRequest(IRequest request) => throw new NotSupportedException();
        public void ExecuteJavaScriptAsync(string code, string scriptUrl, int startLine) => throw new NotSupportedException();
        public Task<JavascriptResponse> EvaluateScriptAsync(string script, string scriptUrl, int startLine,
            TimeSpan? timeout, bool useImmediatelyInvokedFuncExpression)
        {
#if !PORTABLE_OFFSCREEN
            if (browser is not RuntimeBrowser runtime) { throw new NotSupportedException(); }
            var source = reference ?? throw new ObjectDisposedException(nameof(RuntimeFrame));
            var frame = source.Use(pointer =>
            {
                if (((cef_frame_t*)pointer)->is_valid_fn(pointer) == 0)
                {
                    throw new InvalidOperationException("The CEF frame is no longer valid.");
                }
                return new CefFrame(CefReference.Retain(pointer));
            });
            return RuntimeScriptResponse.MapAsync(runtime.EvaluateAsync(frame, script ?? string.Empty, scriptUrl ?? string.Empty, startLine,
                timeout, useImmediatelyInvokedFuncExpression));
#else
            throw new NotSupportedException();
#endif
        }

        public IRequest CreateRequest(bool initializePostData) => throw new NotSupportedException();
        public IUrlRequest CreateUrlRequest(IRequest request, IUrlRequestClient client) => throw new NotSupportedException();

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
