using CefSharp;
using CefSharp.Callback;
using CefSharp.Handler;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class ResourceProbe(IWebBrowser owner) : IResourceRequestHandlerFactory
    {
        private readonly Response body = new();
        private bool selected;
        private bool queried;

        public bool HasHandlers
        {
            get { queried = true; return true; }
        }

        public IResourceRequestHandler GetResourceRequestHandler(IWebBrowser control, IBrowser browser, IFrame frame,
            IRequest request, bool navigation, bool download, string initiator, ref bool disable)
        {
            if (new Uri(request.Url).AbsolutePath != "/probe-resource") return null;
            selected = ReferenceEquals(control, owner) && frame.IsMain && !navigation && !download &&
                Cef.CurrentlyOnThread(CefThreadIds.TID_IO);
            disable = true;
            return new Selection(body);
        }

        private sealed class Selection(Response body) : ResourceRequestHandler
        {
            protected override IResourceHandler GetResourceHandler(IWebBrowser control, IBrowser browser,
                IFrame frame, IRequest request) => request.Method == "GET" && frame.IsMain ? body : null;
        }

        private sealed class Response : IResourceHandler
        {
            private readonly byte[] data = Encoding.UTF8.GetBytes("payload-响应");
            private int offset;
            internal bool Opened;
            internal bool Headers;
            internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Open(IRequest request, out bool handleRequest, ICallback callback)
            {
                Opened = request.Url.EndsWith("/probe-resource") && request.Method == "GET";
                handleRequest = true;
                return true;
            }

            public void GetResponseHeaders(IResponse response, out long responseLength, out string redirectUrl)
            {
                redirectUrl = null;
                responseLength = data.Length;
                try
                {
                    response.ErrorCode = CefErrorCode.None;
                    response.StatusCode = 201;
                    response.StatusText = "Created";
                    response.Charset = "utf-8";
                    response.MimeType = "text/plain";
                    response.Headers = new NameValueCollection { { "X-Fixture", "first" }, { "Cache-Control", "no-store" } };
                    response.SetHeaderByName("X-Fixture", "second", true);
                    Headers = !response.IsReadOnly && response.ErrorCode == CefErrorCode.None &&
                        response.StatusCode == 201 && response.StatusText == "Created" && response.Charset == "utf-8" &&
                        response.MimeType == "text/plain" && response.Headers["Cache-Control"] == "no-store" &&
                        response.GetHeaderByName("X-Fixture") == "second";
                }
                catch (Exception error) { Done.TrySetException(error); }
            }

            public bool Read(Stream output, out int count, IResourceReadCallback callback)
            {
                count = Math.Min(3, Math.Min(data.Length - offset, (int)output.Length));
                if (count == 0) return false;
                output.Write(data, offset, count);
                offset += count;
                return true;
            }

            public bool Skip(long bytes, out long skipped, IResourceSkipCallback callback) { skipped = 0; return false; }
            public bool ProcessRequest(IRequest request, ICallback callback) => false;
            public bool ReadResponse(Stream output, out int count, ICallback callback) { count = 0; return false; }
            public void Cancel() { }
            public void Dispose() => Done.TrySetResult(offset == data.Length);
        }

        internal static async Task VerifyAsync(IWebBrowser control, List<string> results)
        {
            var previous = control.ResourceRequestHandlerFactory;
            var factory = new ResourceProbe(control);
            control.ResourceRequestHandlerFactory = factory;
            try
            {
                if (!ReferenceEquals(control.ResourceRequestHandlerFactory, factory))
                    throw new InvalidOperationException("Resource factory assignment");
                var response = await control.EvaluateScriptAsPromiseAsync("""
                    const r = await fetch('/probe-resource');
                    return [r.status,r.headers.get('X-Fixture'),await r.text()].join('|');
                    """, TimeSpan.FromSeconds(8));
                bool complete = await factory.body.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!complete || !factory.selected || !factory.queried || !factory.body.Opened ||
                    !factory.body.Headers || response.Result is not "201|second|payload-响应")
                    throw new InvalidOperationException($"Resource delivery {complete}/{factory.selected}/{factory.queried}/{factory.body.Opened}/{factory.body.Headers}: {response.Result} {response.Message}");
            }
            finally { control.ResourceRequestHandlerFactory = previous; }
            if (!ReferenceEquals(control.ResourceRequestHandlerFactory, previous))
                throw new InvalidOperationException("Resource factory restore");
            results.Add("resource.response");
        }
    }
}
