using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using CefSharp.Internals;
using CefSharp.PInvoke;
using CefSharp.Structs;
using System;
using System.Diagnostics;
using System.Threading;

namespace CefSharp.Core
{
    public sealed class ManagedCefBrowserAdapter(IWebBrowserInternal control, bool offScreen) : IBrowserAdapter
    {
        private RuntimeBrowser? browser;
        private readonly CefSharpBinding binding = new();
        private int disposed;

        public bool IsDisposed => Volatile.Read(ref disposed) != 0;
        public IJavascriptObjectRepositoryInternal JavascriptObjectRepository => binding.Repository;
        public IJavascriptCallbackFactory JavascriptCallbackFactory => binding;
        public IMethodRunnerQueue MethodRunnerQueue => binding.MethodRunner;

        public void CreateBrowser(IWindowInfo windowInfo, IBrowserSettings browserSettings, IRequestContext? requestContext, string address)
        {
            if (IsDisposed) { throw new ObjectDisposedException(nameof(ManagedCefBrowserAdapter)); }
            if (windowInfo.SharedTextureEnabled || windowInfo.ExternalBeginFrameEnabled)
            {
                throw new NotSupportedException("This Runtime supports CPU rendering.");
            }

            var viewport = control as IRenderWebBrowser;
            bool windowless = offScreen && windowInfo.WindowlessRenderingEnabled;
            if (windowless && viewport == null) { throw new ArgumentException("A windowless browser requires a render handler."); }
            var window = new cef_window_info_t
            {
                parent_window = windowInfo.ParentWindowHandle,
                style = windowInfo.Style,
                ex_style = windowInfo.ExStyle,
                bounds = new cef_rect_t { x = windowInfo.X, y = windowInfo.Y, width = windowInfo.Width, height = windowInfo.Height },
                runtime_style = (cef_runtime_style_t)windowInfo.RuntimeStyle,
                windowless_rendering_enabled = windowless ? 1 : 0
            };
            var settings = new cef_browser_settings_t
            {
                background_color = browserSettings.BackgroundColor,
                windowless_frame_rate = browserSettings.WindowlessFrameRate,
                javascript = (cef_state_t)browserSettings.Javascript,
                webgl = (cef_state_t)browserSettings.WebGl
            };
            var session = Cef.Session;
            var callbacks = new CefBrowserCallbacks(1, 1)
            {
                Opened = identifier => Open(session, identifier, windowless),
                Closing = identifier => GetBrowser(identifier) is IBrowser current &&
                    control.LifeSpanHandler?.DoClose(control, current) == true,
                Closed = Close,
                Navigation = Navigate,
                Download = new RuntimeDownloads(control, () => control.DownloadHandler, session.Post, FindBrowser).Callbacks,
                ResourceRequestHandler = SelectResource,
                BeforeBrowse = (native, frame, request, gesture, redirect) =>
                    RuntimeResourceRequest.Browse(control, control.RequestHandler, FindBrowser, native, frame, request, gesture, redirect)
            };
            if (windowless)
            {
                callbacks.Viewport = () => GetViewport(viewport!);
                callbacks.ScreenPoint = viewport!.GetScreenPoint;
                callbacks.Paint = frame => Paint(viewport, frame);
                callbacks.Popup = change =>
                {
                    if (IsDisposed) { return; }
                    if (change.Bounds is cef_rect_t bounds) { viewport.OnPopupSize(ToRect(bounds)); }
                    if (change.Visible is bool visible) { viewport.OnPopupShow(visible); }
                };
            }
            string url = string.IsNullOrWhiteSpace(address) ? "about:blank" : address;
            binding.Initialize(url);
            Cef.Observe(session.CreateAsync(window, settings, url,
                windowInfo.WindowName, callbacks, (id, pid) => Trace.TraceInformation("CEF renderer {0} for browser {1}.", pid, id),
                (frameId, available) => control.SetCanExecuteJavascriptOnMainFrame(frameId, available), binding,
                RequestContext.Acquire(requestContext)));
        }

        public void Resize(int width, int height) => Volatile.Read(ref browser)?.GetHost().WasResized();

        private IBrowser? FindBrowser(nint native) => native == 0 ? null : GetBrowser(CefBrowser.Identifier(native));

        private nint SelectResource(nint native, nint frame, nint request, bool navigation, bool download, string initiator,
            ref bool disable) => RuntimeResourceRequest.Select(control, control.RequestHandler, control.ResourceRequestHandlerFactory,
                FindBrowser, native, frame, request, navigation, download, initiator, ref disable);

        public IBrowser? GetBrowser(int browserId)
        {
            var target = Volatile.Read(ref browser);
            return target?.Identifier == browserId ? target : null;
        }

        public void OnAfterBrowserCreated(IBrowser created)
        {
            control.OnAfterBrowserCreated(created);
            control.LifeSpanHandler?.OnAfterCreated(control, created);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                binding.Dispose();
                Volatile.Read(ref browser)?.Dispose();
            }
        }

        private void Open(WindowsBrowserSession session, int identifier, bool windowless)
        {
            var created = new RuntimeBrowser(session, identifier, windowless);
            binding.Repository.IsBrowserInitialized = true;
            Volatile.Write(ref browser, created);
            if (IsDisposed) { created.Dispose(); }
            else { OnAfterBrowserCreated(created); }
        }

        private void Close(int identifier)
        {
            var closed = Interlocked.Exchange(ref browser, null);
            if (closed != null)
            {
                closed.Closed();
                Trace.TraceInformation("CEF browser {0} closed on native thread {1}.", identifier, CefThreads.ThreadId);
                control.LifeSpanHandler?.OnBeforeClose(control, closed);
            }
        }

        private void Navigate(CefNavigation navigation)
        {
            var target = Volatile.Read(ref browser);
            if (target == null || IsDisposed || target.Identifier != navigation.BrowserId) { return; }
            using var frame = target.MainFrame;
            if (frame == null) { return; }
            if (navigation.Error == null)
            {
                control.SetAddress(new AddressChangedEventArgs(target, navigation.Url));
                control.OnFrameLoadEnd(new FrameLoadEndEventArgs(target, frame, navigation.StatusCode));
            }
            else
            {
                control.OnLoadError(new LoadErrorEventArgs(target, frame, (CefErrorCode)navigation.StatusCode, navigation.Error, navigation.Url));
            }
            control.SetLoadingStateChange(new LoadingStateChangedEventArgs(target, target.CanGoBack, target.CanGoForward, false));
        }

        private static CefViewport GetViewport(IRenderWebBrowser target)
        {
            var rect = target.GetViewRect();
            var scale = target.GetScreenInfo()?.DeviceScaleFactor ?? 1;
            return new CefViewport(new cef_rect_t { x = rect.X, y = rect.Y, width = Math.Max(1, rect.Width), height = Math.Max(1, rect.Height) },
                scale > 0 && !float.IsInfinity(scale) ? scale : 1);
        }

        private unsafe void Paint(IRenderWebBrowser target, CefPaintFrame frame)
        {
            if (IsDisposed || frame.DirtyRects.Length == 0) { return; }
            var dirty = frame.DirtyRects[0];
            for (int index = 1; index < frame.DirtyRects.Length; index++)
            {
                var next = frame.DirtyRects[index];
                int left = Math.Min(dirty.x, next.x);
                int top = Math.Min(dirty.y, next.y);
                dirty.width = Math.Max(dirty.x + dirty.width, next.x + next.width) - left;
                dirty.height = Math.Max(dirty.y + dirty.height, next.y + next.height) - top;
                dirty.x = left;
                dirty.y = top;
            }
            fixed (byte* pixels = frame.Pixels)
            {
                target.OnPaint(frame.Popup ? PaintElementType.Popup : PaintElementType.View, ToRect(dirty), (nint)pixels, frame.Width, frame.Height);
            }
        }

        private static Rect ToRect(cef_rect_t rect) => new(rect.x, rect.y, rect.width, rect.height);
    }
}
