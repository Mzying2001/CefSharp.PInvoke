using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Cef
{
    // The platform host provides main arguments, the app, the sandbox and the owner-thread dispatcher.
    internal sealed unsafe class CefSession
    {
        private static int initializeAttempted;
        private readonly CefShutdown shutdown;
        private readonly CefReference client;
        private readonly CefBrowserCallbacks defaultCallbacks;
        private readonly CefMessageHandler? defaultMessage;
        internal CefContextReferences ContextReferences { get; } = new CefContextReferences();

        private CefSession(CefHostCallbacks host, CefMessageHandler? message, Action? afterShutdown)
        {
            shutdown = new CefShutdown(host.DispatchToOwner, ReleaseClient, host.HelperPids, afterShutdown);
            defaultMessage = message;
            defaultCallbacks = new CefBrowserCallbacks(host.Width, host.Height)
            {
                Paint = host.Paint, ScaleFactor = host.ScaleFactor, Navigation = host.Navigation,
                Opened = host.BrowserOpened, Closed = host.BrowserClosed, Popup = host.Popup,
                FrameConnection = host.FrameConnection, RendererTerminated = host.RendererTerminated
            };
            client = CreateClient(defaultCallbacks, message);
        }

        private CefReference CreateClient(CefBrowserCallbacks callbacks, CefMessageHandler? message) =>
            CefClient.Create(browser =>
            {
                shutdown.BrowserOpened(browser);
                callbacks.Opened?.Invoke(CefBrowser.Identifier(browser));
            }, browser =>
            {
                int id = CefBrowser.Identifier(browser);
                callbacks.Download?.Closed(id);
                shutdown.BrowserClosed(browser);
                callbacks.Closed?.Invoke(id);
            }, callbacks.Width, callbacks.Height, callbacks.Paint, callbacks.ScaleFactor, callbacks.Navigation, message,
                callbacks.Popup, callbacks.Viewport, callbacks.ScreenPoint, callbacks.Closing,
                callbacks.FrameConnection, callbacks.RendererTerminated, callbacks.ResourceRequestHandler, callbacks.BeforeBrowse, callbacks.Download,
                callbacks.LoadingStateChanged, callbacks.ImeRangeChanged, callbacks.CursorChange, callbacks.BorrowedPaint, callbacks.AddressChanged);

        private void ReleaseClient()
        {
            ContextReferences.Dispose();
            client.Dispose();
        }

        internal static CefSession? TryInitialize(string installationRoot, ref cef_main_args_t args, ref cef_settings_t settings,
            CefHostCallbacks host, CefReference? app, nint sandbox = 0, CefMessageHandler? message = null, Action? afterShutdown = null)
        {
            CefLibrary.Load(installationRoot);
            var session = new CefSession(host, message, afterShutdown);
            bool started = false;
            try
            {
                if (Interlocked.Exchange(ref initializeAttempted, 1) != 0)
                {
                    throw new InvalidOperationException("CEF initialization has already been attempted in this process.");
                }
                settings.size = (nuint)sizeof(cef_settings_t);
                fixed (cef_main_args_t* mainArgs = &args)
                fixed (cef_settings_t* cefSettings = &settings)
                {
                    nint nativeArgs = (nint)mainArgs;
                    nint nativeSettings = (nint)cefSettings;
                    int initialized = app == null ? NativeMethods.cef_initialize(nativeArgs, nativeSettings, 0, sandbox) :
                        app.Use(pointer =>
                        {
                            CefReference.AddRef(pointer);
                            return NativeMethods.cef_initialize(nativeArgs, nativeSettings, pointer, sandbox);
                        });
                    // A singleton relaunch also returns false. The host decides how to report the exit code.
                    started = initialized != 0;
                }
                return started ? session : null;
            }
            finally
            {
                if (!started) { session.ReleaseClient(); }
            }
        }

        internal int CreateBrowser(ref cef_window_info_t window, ref cef_browser_settings_t settings, string url,
            CefBrowserCallbacks? callbacks = null, CefMessageHandler? message = null, CefReference? extraInfo = null,
            CefReference? requestContext = null, CefGetResourceRequestHandler? resourceRequestHandler = null,
            CefBeforeBrowse? beforeBrowse = null, CefDownloadCallbacks? download = null)
        {
            CefThreads.Require(cef_thread_id_t.TID_UI);
            shutdown.RequireOpen();
            using var browserClient = callbacks != null ? CreateClient(callbacks, message) :
                resourceRequestHandler != null || beforeBrowse != null || download != null
                    ? CreateClient(defaultCallbacks.ForBrowser(resourceRequestHandler, beforeBrowse, download), defaultMessage) : null;
            window.size = (nuint)sizeof(cef_window_info_t);
            settings.size = (nuint)sizeof(cef_browser_settings_t);
            fixed (cef_window_info_t* windowInfo = &window)
            fixed (cef_browser_settings_t* browserSettings = &settings)
            fixed (char* text = url)
            {
                var nativeUrl = CefStrings.Borrow(text, url.Length);
                nint windowPointer = (nint)windowInfo;
                nint settingsPointer = (nint)browserSettings;
                nint urlPointer = (nint)(&nativeUrl);
                nint browser = (browserClient ?? client).Use(pointer =>
                {
                    return extraInfo == null ? CreateNative(0) : extraInfo.Use(CreateNative);

                    nint CreateNative(nint info)
                    {
                        return requestContext == null ? WithContext(0) : requestContext.Use(WithContext);

                        nint WithContext(nint context)
                        {
                            CefReference.AddRef(pointer);
                            if (info != 0) { CefReference.AddRef(info); }
                            if (context != 0) { CefReference.AddRef(context); }
                            return NativeMethods.cef_browser_host_create_browser_sync(windowPointer, pointer, urlPointer,
                                settingsPointer, info, context);
                        }
                    }
                });
                if (browser == 0)
                {
                    throw new InvalidOperationException("CEF could not create the browser.");
                }
                using var owned = CefReference.Take(browser);
                return CefBrowser.Identifier(browser);
            }
        }

        internal Task Post(long requestId, cef_thread_id_t thread, Action action) => shutdown.Submit(requestId, thread, action);

        internal CefBrowser GetBrowser(int id)
        {
            CefThreads.Require(cef_thread_id_t.TID_UI);
            return shutdown.GetBrowser(id);
        }

        internal Task CloseBrowserAsync(int id) => shutdown.CloseBrowserAsync(id);

        internal Task StopAsync(TimeSpan timeout) => shutdown.StopAsync(timeout);
    }

    internal delegate nint CefGetResourceRequestHandler(nint browser, nint frame, nint request,
        bool navigation, bool download, string initiator, ref bool disableDefault);
    internal delegate bool CefBeforeBrowse(nint browser, nint frame, nint request, bool gesture, bool redirect);

    internal sealed class CefBrowserCallbacks(int width, int height)
    {
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal float? ScaleFactor { get; set; }
        internal Action<int>? Opened { get; set; }
        internal Func<int, bool>? Closing { get; set; }
        internal Action<int, bool, bool, bool>? LoadingStateChanged { get; set; }
        internal Action<int>? Closed { get; set; }
        internal Action<CefPaintFrame>? Paint { get; set; }
        internal CefBorrowedPaint? BorrowedPaint { get; set; }
        internal Action<CefNavigation>? Navigation { get; set; }
        internal Action<CefPopupChange>? Popup { get; set; }
        internal Func<CefViewport>? Viewport { get; set; }
        internal Action<nint, string>? AddressChanged { get; set; }
        internal CefCursorChange? CursorChange { get; set; }
        internal CefScreenPoint? ScreenPoint { get; set; }
        internal Action<int, int, int, cef_rect_t[]>? ImeRangeChanged { get; set; }
        internal Action<nint, nint, bool>? FrameConnection { get; set; }
        internal Action<nint, cef_termination_status_t, int, string>? RendererTerminated { get; set; }
        internal CefGetResourceRequestHandler? ResourceRequestHandler { get; set; }
        internal CefBeforeBrowse? BeforeBrowse { get; set; }
        internal CefDownloadCallbacks? Download { get; set; }

        internal CefBrowserCallbacks ForBrowser(CefGetResourceRequestHandler? resource, CefBeforeBrowse? beforeBrowse, CefDownloadCallbacks? download)
        {
            var callbacks = (CefBrowserCallbacks)MemberwiseClone();
            callbacks.ResourceRequestHandler = resource;
            callbacks.BeforeBrowse = beforeBrowse;
            callbacks.Download = download;
            return callbacks;
        }
    }

    internal sealed class CefHostCallbacks
    {
        internal CefHostCallbacks(Action<Action> dispatchToOwner, Func<IEnumerable<int>> helperPids, int width,
            int height, Action<CefPaintFrame>? paint)
        {
            DispatchToOwner = dispatchToOwner;
            HelperPids = helperPids;
            Width = width;
            Height = height;
            Paint = paint;
        }

        internal Action<Action> DispatchToOwner { get; }
        internal Func<IEnumerable<int>> HelperPids { get; }
        internal int Width { get; }
        internal int Height { get; }
        internal Action<CefPaintFrame>? Paint { get; }
        internal float? ScaleFactor { get; set; }
        internal Action<CefNavigation>? Navigation { get; set; }
        internal Action<int>? BrowserOpened { get; set; }
        internal Action<int>? BrowserClosed { get; set; }
        internal Action<CefPopupChange>? Popup { get; set; }
        internal Action<nint, nint, bool>? FrameConnection { get; set; }
        internal Action<nint, cef_termination_status_t, int, string>? RendererTerminated { get; set; }
    }
}
