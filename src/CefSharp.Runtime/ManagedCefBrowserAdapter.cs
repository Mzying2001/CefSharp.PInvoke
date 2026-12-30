using Range = CefSharp.Structs.Range;
using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using CefSharp.Enums;
using CefSharp.Internals;
using CefSharp.PInvoke;
using CefSharp.Structs;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    /// <summary>Connects a CefSharp control to a CEF browser and its JavaScript bindings.</summary>
    /// <param name="control">The CefSharp control that receives browser callbacks.</param>
    /// <param name="offScreen">Whether the adapter can create a windowless browser.</param>
    public partial class ManagedCefBrowserAdapter(IWebBrowserInternal control, bool offScreen) : IBrowserAdapter
    {
        private RuntimeBrowser? mainBrowser;
        private IBrowserHost? mainHost;
        private readonly ConcurrentDictionary<int, RuntimeBrowser> browsers = new();
        private readonly CefSharpBinding binding = new();
        private int disposed;

        /// <summary>Gets whether disposal of the adapter has started.</summary>
        public virtual bool IsDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>Gets the repository that holds objects exposed to JavaScript.</summary>
        public virtual IJavascriptObjectRepositoryInternal JavascriptObjectRepository => binding.Repository;

        /// <summary>Gets the factory that resolves JavaScript callback handles.</summary>
        public virtual IJavascriptCallbackFactory JavascriptCallbackFactory => binding;

        /// <summary>Gets the queue that dispatches JavaScript calls to registered .NET objects.</summary>
        public virtual IMethodRunnerQueue MethodRunnerQueue => binding.MethodRunner;

        /// <summary>Starts creating a browser for the control.</summary>
        /// <param name="windowInfo">The native window or windowless configuration.</param>
        /// <param name="browserSettings">The settings applied to the new browser.</param>
        /// <param name="requestContext">The request context, or <see langword="null"/> to use the global context.</param>
        /// <param name="address">The initial address to navigate to.</param>
        /// <exception cref="PlatformNotSupportedException">The platform cannot supply the requested native window or texture handle.</exception>
        public virtual void CreateBrowser(IWindowInfo windowInfo, IBrowserSettings browserSettings, IRequestContext? requestContext, string address)
        {
            if (IsDisposed) { throw new ObjectDisposedException(nameof(ManagedCefBrowserAdapter)); }
#if !CEF_WINDOWS
            if (windowInfo.SharedTextureEnabled)
                throw new PlatformNotSupportedException("CefSharp shared texture handles require Windows.");
#endif

            var viewport = control as IRenderWebBrowser;
            bool windowless = offScreen && windowInfo.WindowlessRenderingEnabled;
            if (windowless && viewport == null) { throw new ArgumentException("A windowless browser requires a render handler."); }
#if !CEF_WINDOWS
            if (!windowless) { throw new PlatformNotSupportedException("Only windowless browsers are supported."); }
#endif
            var window = new cef_window_info_t
            {
#if CEF_WINDOWS
                parent_window = windowInfo.ParentWindowHandle,
                style = windowInfo.Style,
                ex_style = windowInfo.ExStyle,
#endif
                bounds = new cef_rect_t { x = windowInfo.X, y = windowInfo.Y, width = windowInfo.Width, height = windowInfo.Height },
                runtime_style = (cef_runtime_style_t)windowInfo.RuntimeStyle,
                shared_texture_enabled = windowless && windowInfo.SharedTextureEnabled ? 1 : 0,
                external_begin_frame_enabled = windowless && windowInfo.ExternalBeginFrameEnabled ? 1 : 0,
                windowless_rendering_enabled = windowless ? 1 : 0
            };
            var settings = new cef_browser_settings_t
            {
                default_font_size = browserSettings.DefaultFontSize,
                default_fixed_font_size = browserSettings.DefaultFixedFontSize,
                minimum_font_size = browserSettings.MinimumFontSize,
                minimum_logical_font_size = browserSettings.MinimumLogicalFontSize,
                remote_fonts = (cef_state_t)browserSettings.RemoteFonts,
                javascript = (cef_state_t)browserSettings.Javascript,
                javascript_close_windows = (cef_state_t)browserSettings.JavascriptCloseWindows,
                javascript_access_clipboard = (cef_state_t)browserSettings.JavascriptAccessClipboard,
                javascript_dom_paste = (cef_state_t)browserSettings.JavascriptDomPaste,
                image_loading = (cef_state_t)browserSettings.ImageLoading,
                image_shrink_standalone_to_fit = (cef_state_t)browserSettings.ImageShrinkStandaloneToFit,
                text_area_resize = (cef_state_t)browserSettings.TextAreaResize,
                tab_to_links = (cef_state_t)browserSettings.TabToLinks,
                local_storage = (cef_state_t)browserSettings.LocalStorage,
                databases_deprecated = (cef_state_t)browserSettings.Databases,
                webgl = (cef_state_t)browserSettings.WebGl,
                chrome_status_bubble = (cef_state_t)browserSettings.ChromeStatusBubble,
                chrome_zoom_bubble = (cef_state_t)browserSettings.ChromeZoomBubble,
                background_color = browserSettings.BackgroundColor,
                windowless_frame_rate = browserSettings.WindowlessFrameRate
            };
            var fonts = new BrowserFonts(
                browserSettings.StandardFontFamily,
                browserSettings.FixedFontFamily,
                browserSettings.SerifFontFamily,
                browserSettings.SansSerifFontFamily,
                browserSettings.CursiveFontFamily,
                browserSettings.FantasyFontFamily,
                browserSettings.DefaultEncoding);
            var session = Cef.Session;
            var callbacks = CreateCallbacks(session, windowless, viewport);
            string url = string.IsNullOrWhiteSpace(address) ? "about:blank" : address;
            binding.Initialize(url);
            Cef.Observe(session.CreateAsync(window, settings, url,
                windowInfo.WindowName, callbacks, ready => Trace.TraceInformation("CEF renderer {0} for browser {1}.", ready.ProcessId, ready.BrowserId),
                error => Trace.TraceError(error.Message),
                ContextAvailable, ContextChanged, binding,
                RequestContext.Acquire(requestContext), fonts: fonts));
        }

        private CefBrowserCallbacks CreateCallbacks(BrowserSession session, bool windowless, IRenderWebBrowser? viewport)
        {
            var callbacks = new CefBrowserCallbacks(1, 1)
            {
                Opened = identifier => Open(session, identifier),
                Closing = identifier => GetBrowser(identifier) is IBrowser current &&
                    control.LifeSpanHandler?.DoClose(control, current) == true,
                Closed = Close,
                Page = PageCallbacks(),
                FrameEvent = FrameChanged,
                RendererTerminated = (native, status, code, error) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser browser)
                        control.RequestHandler?.OnRenderProcessTerminated(control, browser, (CefTerminationStatus)status, code, error);
                },
                AddressChanged = (native, url) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser target)
                    {
                        var args = new AddressChangedEventArgs(target, url);
                        if (MainBrowser(target.Identifier) != null) { control.SetAddress(args); }
                        control.DisplayHandler?.OnAddressChanged(control, args);
                    }
                },
                LoadingStateChanged = (id, loading, back, forward) =>
                {
                    if (!IsDisposed && GetBrowser(id) is IBrowser target)
                    {
                        var args = new LoadingStateChangedEventArgs(target, back, forward, loading);
                        if (MainBrowser(id) != null) { control.SetLoadingStateChange(args); }
                        control.LoadHandler?.OnLoadingStateChange(control, args);
                    }
                },
                Download = new RuntimeDownloads(control, () => control.DownloadHandler, session.Post, FindBrowser).Callbacks,
                ResourceRequestHandler = SelectResource,
                BeforeBrowse = (native, frame, request, gesture, redirect) =>
                    RuntimeResourceRequest.Browse(control, control.RequestHandler, FindBrowser, native, frame, request, gesture, redirect)
            };
            callbacks.CursorChange = CursorChanged;
            if (windowless)
            {
                callbacks.Accessibility = (tree, pointer) =>
                {
                    if (IsDisposed || viewport!.AccessibilityHandler is not IAccessibilityHandler handler) { return; }
                    var value = new RuntimeValue(CefReference.Retain(pointer));
                    if (tree) { handler.OnAccessibilityTreeChange(value); }
                    else { handler.OnAccessibilityLocationChange(value); }
                };
                callbacks.Viewport = () => GetViewport(viewport!);
                callbacks.ScreenPoint = viewport!.GetScreenPoint;
                callbacks.Page!.VirtualKeyboard = (id, mode) =>
                {
                    if (!IsDisposed && MainBrowser(id) is IBrowser browser)
                        viewport.OnVirtualKeyboardRequested(browser, (TextInputMode)mode);
                };
#if CEF_WINDOWS
                callbacks.Page!.AcceleratedPaint = (id, popup, dirty, texture, format) =>
                {
                    if (!IsDisposed && MainBrowser(id) != null)
                        viewport.OnAcceleratedPaint(popup ? PaintElementType.Popup : PaintElementType.View,
                            ToRect(DirtyBounds(dirty)), new AcceleratedPaintInfo(texture, (ColorType)format));
                };
#endif
                callbacks.BorrowedPaint = (id, popup, dirty, pixels, width, height) =>
                {
                    if (MainBrowser(id) != null) { Paint(viewport, popup, dirty, pixels, width, height); }
                };
                callbacks.ImeRangeChanged = (id, from, to, bounds) =>
                {
                    if (!IsDisposed && MainBrowser(id) != null)
                    {
                        viewport.OnImeCompositionRangeChanged(new Range(from, to), Array.ConvertAll(bounds, ToRect));
                    }
                };
                callbacks.Popup = change =>
                {
                    if (IsDisposed || MainBrowser(change.BrowserId) == null) { return; }
                    if (change.Bounds is cef_rect_t bounds) { viewport.OnPopupSize(ToRect(bounds)); }
                    if (change.Visible is bool visible) { viewport.OnPopupShow(visible); }
                };
            }
            return callbacks;
        }

        private void ContextAvailable(int id, string frameId, bool available)
        {
            if (!IsDisposed && MainBrowser(id) != null) { control.SetCanExecuteJavascriptOnMainFrame(frameId, available); }
        }

        private nint CreatePopupClient(string url, bool windowless)
        {
            var session = Cef.Session;
            binding.Initialize(url);
            var callbacks = CreateCallbacks(session, windowless, control as IRenderWebBrowser);
            using var client = session.CreatePopupClient(callbacks, ContextAvailable, ContextChanged, binding);
            return client.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return pointer;
            });
        }

        private unsafe bool CursorChanged(nint native, nint cursor, int value, nint info)
        {
            if (IsDisposed || FindBrowser(native) is not IBrowser target) { return false; }
            var type = (CursorType)value;
            CursorInfo custom = default;
            // CEF owns the cursor handle and custom pixels for the duration of this callback.
            if (type == CursorType.Custom && info != 0)
            {
                var data = (cef_cursor_info_t*)info;
                custom = new CursorInfo(data->buffer, new Point(data->hotspot.x, data->hotspot.y),
                    data->image_scale_factor, new Size(data->size.width, data->size.height));
            }
            if (control.DisplayHandler?.OnCursorChange(control, target, cursor, type, custom) == true) { return true; }
            if (MainBrowser(target.Identifier) != null) { (control as IRenderWebBrowser)?.OnCursorChange(cursor, type, custom); }
            return false;
        }

        /// <summary>Resizes the browser HWND, or refreshes a windowless viewport without an HWND.</summary>
        /// <param name="width">The child window width in pixels.</param>
        /// <param name="height">The child window height in pixels.</param>
        public virtual void Resize(int width, int height)
        {
            var target = Volatile.Read(ref mainBrowser);
            if (target == null || target.IsDisposed) { return; }
            var host = target.GetHost();
#if CEF_WINDOWS
            target.Queue(() =>
            {
                const uint noMoveOrZOrderOrActivation = 0x0002 | 0x0004 | 0x0010;
                // The control can release its host before CEF closes the browser.
                IntPtr handle;
                try { handle = host.GetWindowHandle(); }
                catch (ObjectDisposedException) when (host.IsDisposed) { return; }
                // WPF supplies an embedding HWND even when rendering off screen.
                if (handle == IntPtr.Zero)
                {
                    if (host.WindowRenderingDisabled) { host.WasResized(); }
                    return;
                }
                if (!SetWindowPos(handle, IntPtr.Zero, 0, 0, width, height, noMoveOrZOrderOrActivation))
                {
                    Trace.TraceError("Resize of browser {0} failed with Win32 error {1}.", target.Identifier, Marshal.GetLastWin32Error());
                }
            });
#else
            if (!host.WindowRenderingDisabled) { throw new PlatformNotSupportedException(); }
            host.WasResized();
#endif
        }

#if CEF_WINDOWS
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

#endif
        private bool DispatchRequest<T>(nint native, T callback, Func<IRequestHandler, IBrowser, T, bool> dispatch)
            where T : IDisposable
        {
            bool handled = false;
            try
            {
                handled = !IsDisposed && control.RequestHandler is IRequestHandler handler &&
                    FindBrowser(native) is IBrowser browser && dispatch(handler, browser, callback);
                return handled;
            }
            finally { if (!handled) { callback.Dispose(); } }
        }

        private IBrowser? FindBrowser(nint native) => native == 0 ? null : GetBrowser(CefBrowser.Identifier(native));

        private nint SelectResource(nint native, nint frame, nint request, bool navigation, bool download, string initiator,
            ref bool disable) => RuntimeResourceRequest.Select(control, control.RequestHandler, control.ResourceRequestHandlerFactory,
                FindBrowser, native, frame, request, navigation, download, initiator, ref disable);

        private RuntimeBrowser? MainBrowser(int browserId)
        {
            var main = Volatile.Read(ref mainBrowser);
            return main?.Identifier == browserId ? main : null;
        }

        /// <summary>Looks up the main browser or a popup associated with this adapter.</summary>
        /// <param name="browserId">The CEF browser identifier to match.</param>
        /// <returns>The matching browser, or <see langword="null"/> if the adapter has no matching browser.</returns>
        public virtual IBrowser? GetBrowser(int browserId) =>
            browsers.TryGetValue(browserId, out var target) ? target : null;

        /// <summary>Notifies the control and its lifespan handler that the browser is ready.</summary>
        /// <param name="created">The browser that CEF created.</param>
        public virtual void OnAfterBrowserCreated(IBrowser created)
        {
            if (MainBrowser(created.Identifier) != null) { control.OnAfterBrowserCreated(created); }
            control.LifeSpanHandler?.OnAfterCreated(control, created);
        }

        /// <summary>Releases the JavaScript bindings and requests disposal of the associated browsers.</summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~ManagedCefBrowserAdapter() => Dispose(false);

        /// <summary>Releases managed browser state during explicit disposal.</summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing) { return; }
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                binding.Dispose();
                Interlocked.Exchange(ref mainHost, null)?.Dispose();
                foreach (var target in browsers.Values) { target.Dispose(); }
            }
        }

        private void Open(BrowserSession session, int identifier)
        {
            var created = new RuntimeBrowser(session, identifier);
            BrowserRefCounter.Instance.Increment(control.GetType());
            browsers[identifier] = created;
            if (!created.IsPopup || (control.HasParent && mainBrowser == null))
            {
                binding.Repository.IsBrowserInitialized = true;
                Interlocked.Exchange(ref mainHost, created.GetHost())?.Dispose();
                Volatile.Write(ref mainBrowser, created);
            }
            // A browser created after Dispose took its snapshot must still be closed.
            if (IsDisposed) { created.Dispose(); }
            else { OnAfterBrowserCreated(created); }
        }

        private void Close(int identifier)
        {
            if (browsers.TryRemove(identifier, out var closed))
            {
                Interlocked.CompareExchange(ref mainBrowser, null, closed);
                try
                {
                    closed.Closed();
                    Trace.TraceInformation("CEF browser {0} closed on native thread {1}.", identifier, CefThreads.ThreadId);
                    control.LifeSpanHandler?.OnBeforeClose(control, closed);
                }
                finally { BrowserRefCounter.Instance.Decrement(control.GetType()); }
            }
        }

        private void ContextChanged(nint native, nint pointer, bool created)
        {
            var handler = control.RenderProcessMessageHandler;
            if (handler == null || IsDisposed || FindBrowser(native) is not RuntimeBrowser target) { return; }
            using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
            if (created) { handler.OnContextCreated(control, target, frame); }
            else { handler.OnContextReleased(control, target, frame); }
        }

        private void FrameChanged(nint native, FrameEventKind kind, nint frame, nint next, bool reattached)
        {
            if (IsDisposed || control.FrameHandler is not IFrameHandler handler) { return; }
            var existing = FindBrowser(native);
            using var temporary = existing == null ? new RequestBrowserView(native) : null;
            IBrowser target = existing ?? temporary!;
            using var current = frame == 0 ? null : new RuntimeFrame(target, CefReference.Retain(frame));
            using var replacement = next == 0 ? null : new RuntimeFrame(target, CefReference.Retain(next));
            switch (kind)
            {
                case FrameEventKind.Created: handler.OnFrameCreated(control, target, current!); break;
                case FrameEventKind.Attached: handler.OnFrameAttached(control, target, current!, reattached); break;
                case FrameEventKind.Detached: handler.OnFrameDetached(control, target, current!); break;
                case FrameEventKind.MainChanged: handler.OnMainFrameChanged(control, target, current, replacement); break;
            }
        }

        private unsafe bool BeforePopup(nint browser, nint frame, string url, string name, int disposition,
            bool gesture, nint features, nint window, nint options, nint noScript, nint client)
        {
            if (IsDisposed || FindBrowser(browser) is not RuntimeBrowser target) { return true; }
            if (control.LifeSpanHandler is not ILifeSpanHandler handler) { return false; }
            var f = (cef_popup_features_t*)features;
            var popup = new PopupFeatures(f->xSet != 0 ? f->x : null, f->ySet != 0 ? f->y : null,
                f->widthSet != 0 ? f->width : null, f->heightSet != 0 ? f->height : null, f->isPopup != 0);
            var info = (cef_window_info_t*)window;
            using var configuration = new WindowInfo
            {
#if CEF_WINDOWS
                ParentWindowHandle = info->parent_window, Style = info->style, ExStyle = info->ex_style,
                WindowName = CefStrings.Read(&info->window_name),
#endif
                X = info->bounds.x, Y = info->bounds.y, Width = info->bounds.width, Height = info->bounds.height,
                RuntimeStyle = (CefRuntimeStyle)info->runtime_style,
                ExternalBeginFrameEnabled = info->external_begin_frame_enabled != 0,
                SharedTextureEnabled = info->shared_texture_enabled != 0,
                WindowlessRenderingEnabled = info->windowless_rendering_enabled != 0
            };
            var native = (cef_browser_settings_t*)options;
            using var settings = new BrowserSettings
            {
                DefaultFontSize = native->default_font_size,
                DefaultFixedFontSize = native->default_fixed_font_size,
                MinimumFontSize = native->minimum_font_size,
                MinimumLogicalFontSize = native->minimum_logical_font_size,
                RemoteFonts = (CefState)native->remote_fonts,
                Javascript = (CefState)native->javascript,
                JavascriptCloseWindows = (CefState)native->javascript_close_windows,
                JavascriptAccessClipboard = (CefState)native->javascript_access_clipboard,
                JavascriptDomPaste = (CefState)native->javascript_dom_paste,
                ImageLoading = (CefState)native->image_loading,
                ImageShrinkStandaloneToFit = (CefState)native->image_shrink_standalone_to_fit,
                TextAreaResize = (CefState)native->text_area_resize,
                TabToLinks = (CefState)native->tab_to_links,
                LocalStorage = (CefState)native->local_storage,
                Databases = (CefState)native->databases_deprecated,
                WebGl = (CefState)native->webgl,
                ChromeStatusBubble = (CefState)native->chrome_status_bubble,
                ChromeZoomBubble = (CefState)native->chrome_zoom_bubble,
                BackgroundColor = native->background_color,
                WindowlessFrameRate = native->windowless_frame_rate,
            };
            using var current = new RuntimeFrame(target, CefReference.Retain(frame));
            bool isolated = noScript != 0 && *(int*)noScript != 0;
            if (handler.OnBeforePopup(control, target, current, url, name, (WindowOpenDisposition)disposition,
                gesture, popup, configuration, settings, ref isolated, out var replacement)) { return true; }
            ManagedCefBrowserAdapter? destination = null;
            if (replacement != null)
            {
                if (client == 0 || replacement is not IWebBrowserInternal view || ReferenceEquals(view, control) ||
                    view.BrowserAdapter is not ManagedCefBrowserAdapter adapter || adapter.IsDisposed ||
                    adapter.mainBrowser != null || (configuration.WindowlessRenderingEnabled && view is not IRenderWebBrowser))
                    return true;
                destination = adapter;
            }
            if (noScript != 0) { *(int*)noScript = isolated ? 1 : 0; }
#if CEF_WINDOWS
            info->parent_window = configuration.ParentWindowHandle;
            info->style = configuration.Style;
            info->ex_style = configuration.ExStyle;
            if (configuration.WindowName != CefStrings.Read(&info->window_name))
                CefStrings.CopyTo(configuration.WindowName, &info->window_name);
#endif
            info->bounds = new cef_rect_t { x = configuration.X, y = configuration.Y,
                width = configuration.Width, height = configuration.Height };
            info->runtime_style = (cef_runtime_style_t)configuration.RuntimeStyle;
            info->external_begin_frame_enabled = configuration.WindowlessRenderingEnabled && configuration.ExternalBeginFrameEnabled ? 1 : 0;
#if CEF_WINDOWS
            info->shared_texture_enabled = configuration.WindowlessRenderingEnabled && configuration.SharedTextureEnabled ? 1 : 0;
#endif
            info->windowless_rendering_enabled = configuration.WindowlessRenderingEnabled ? 1 : 0;
            native->default_font_size = settings.DefaultFontSize;
            native->default_fixed_font_size = settings.DefaultFixedFontSize;
            native->minimum_font_size = settings.MinimumFontSize;
            native->minimum_logical_font_size = settings.MinimumLogicalFontSize;
            native->remote_fonts = (cef_state_t)settings.RemoteFonts;
            native->javascript = (cef_state_t)settings.Javascript;
            native->javascript_close_windows = (cef_state_t)settings.JavascriptCloseWindows;
            native->javascript_access_clipboard = (cef_state_t)settings.JavascriptAccessClipboard;
            native->javascript_dom_paste = (cef_state_t)settings.JavascriptDomPaste;
            native->image_loading = (cef_state_t)settings.ImageLoading;
            native->image_shrink_standalone_to_fit = (cef_state_t)settings.ImageShrinkStandaloneToFit;
            native->text_area_resize = (cef_state_t)settings.TextAreaResize;
            native->tab_to_links = (cef_state_t)settings.TabToLinks;
            native->local_storage = (cef_state_t)settings.LocalStorage;
            native->databases_deprecated = (cef_state_t)settings.Databases;
            native->webgl = (cef_state_t)settings.WebGl;
            native->chrome_status_bubble = (cef_state_t)settings.ChromeStatusBubble;
            native->chrome_zoom_bubble = (cef_state_t)settings.ChromeZoomBubble;
            native->background_color = settings.BackgroundColor;
            native->windowless_frame_rate = settings.WindowlessFrameRate;
            if (destination != null)
            {
                var view = (IWebBrowserInternal)replacement!;
                view.HasParent = true;
                *(nint*)client = destination.CreatePopupClient(url, configuration.WindowlessRenderingEnabled);
            }
            return false;
        }

        private CefPageCallbacks PageCallbacks()
        {
            string? tooltip = null;
            return new CefPageCallbacks
            {
                ContextMenu = CreateContextMenuHandler,
                Dialog = CreateDialogHandler,
                JsDialog = CreateJsDialogHandler,
                Permission = CreatePermissionHandler,
                Drag = CreateDragHandler,
                StartDrag = (data, mask, x, y) =>
                {
                    if (IsDisposed || control is not IRenderWebBrowser view) { return false; }
                    CefReference.AddRef(data);
                    using var payload = new DragData(data);
                    return view.StartDragging(payload, (DragOperationsMask)mask, x, y);
                },
                DragCursor = mask =>
                {
                    if (!IsDisposed && control is IRenderWebBrowser view) { view.UpdateDragCursor((DragOperationsMask)mask); }
                },
                Focus = CreateFocusHandler,
                Keyboard = CreateKeyboardHandler,
                Audio = CreateAudioHandler,
                BeforePopup = BeforePopup,
                FindResult = (native, id, count, rect, ordinal, final) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser target)
                        control.FindHandler?.OnFindResult(control, target, id, count, ToRect(rect), ordinal, final);
                },
                RenderViewReady = native =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser browser)
                        control.RequestHandler?.OnRenderViewReady(control, browser);
                },
                DocumentAvailable = native =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser browser)
                        control.RequestHandler?.OnDocumentAvailableInMainFrame(control, browser);
                },
                OpenFromTab = (native, pointer, url, disposition, gesture) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser browser || control.RequestHandler is not IRequestHandler handler)
                        return false;
                    using var frame = pointer == 0 ? null : new RuntimeFrame(browser, CefReference.Retain(pointer));
                    return handler.OnOpenUrlFromTab(control, browser, frame, url, (WindowOpenDisposition)disposition, gesture);
                },
                CertificateError = (native, error, url, info, callback) =>
                    DispatchRequest(native, new RequestContinuation(callback), (handler, browser, reply) =>
                        handler.OnCertificateError(control, browser, (CefErrorCode)error, url, new RuntimeSslInfo(info), reply)),
                SelectCertificate = (native, proxy, host, port, count, list, callback) =>
                    DispatchRequest(native, new ClientCertificateChoice(callback, count, list), (handler, browser, reply) =>
                        handler.OnSelectClientCertificate(control, browser, proxy, host, port, reply.Choices, reply)),
                Credentials = (native, origin, proxy, host, port, realm, scheme, callback) =>
                    DispatchRequest(native, new UrlRequest.Authentication(CefReference.Retain(callback)), (handler, browser, reply) =>
                        handler.GetAuthCredentials(control, browser, origin, proxy, host, port, realm, scheme, reply)),
                UncaughtException = (native, pointer, message, stack) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
                    control.RenderProcessMessageHandler?.OnUncaughtException(control, target, frame, new JavascriptException
                    {
                        Message = message,
                        StackTrace = Array.ConvertAll(stack, entry => new JavascriptStackFrame
                        {
                            FunctionName = entry.Function, LineNumber = entry.Line,
                            ColumnNumber = entry.Column, SourceName = entry.Source
                        })
                    });
                },
                JavascriptMessage = (native, pointer, value) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
                    control.SetJavascriptMessageReceived(new JavascriptMessageReceivedEventArgs(target, frame, value));
                },
                FocusedNode = (native, pointer, tag, attributes) =>
                {
                    if (IsDisposed || !CefSharpSettings.FocusedNodeChangedEnabled ||
                        FindBrowser(native) is not IBrowser target) { return; }
                    using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
                    control.RenderProcessMessageHandler?.OnFocusedNodeChanged(control, target, frame,
                        tag.Length == 0 ? null : new DomNode(tag, attributes));
                },
                Start = (native, pointer, transition) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
                    var args = new FrameLoadStartEventArgs(target, frame, (TransitionType)transition);
                    control.OnFrameLoadStart(args);
                    control.LoadHandler?.OnFrameLoadStart(control, args);
                },
                Complete = (native, pointer, status, error, url) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    using var frame = new RuntimeFrame(target, CefReference.Retain(pointer));
                    if (error == null)
                    {
                        var args = new FrameLoadEndEventArgs(target, frame, status);
                        control.OnFrameLoadEnd(args);
                        control.LoadHandler?.OnFrameLoadEnd(control, args);
                    }
                    else
                    {
                        var args = new LoadErrorEventArgs(target, frame, (CefErrorCode)status, error, url);
                        control.OnLoadError(args);
                        control.LoadHandler?.OnLoadError(control, args);
                    }
                },
                Title = (native, title) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    var args = new TitleChangedEventArgs(target, title);
                    control.SetTitle(args);
                    control.DisplayHandler?.OnTitleChanged(control, args);
                },
                Status = (native, value) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return; }
                    var args = new StatusMessageEventArgs(target, value);
                    control.OnStatusMessage(args);
                    control.DisplayHandler?.OnStatusMessage(control, args);
                },
                Tooltip = (native, value) =>
                {
                    if (IsDisposed || tooltip == value) { return true; }
                    var handled = control.DisplayHandler?.OnTooltipChanged(control, ref value) ?? true;
                    tooltip = value;
                    control.SetTooltipText(value);
                    return handled;
                },
                Console = (native, level, message, source, line) =>
                {
                    if (IsDisposed || FindBrowser(native) is not IBrowser target) { return false; }
                    var args = new ConsoleMessageEventArgs(target, (LogSeverity)level, message, source, line);
                    control.OnConsoleMessage(args);
                    return control.DisplayHandler?.OnConsoleMessage(control, args) == true;
                },
                Progress = (native, value) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser target)
                        control.DisplayHandler?.OnLoadingProgressChange(control, target, value);
                },
                Fullscreen = (native, value) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser target)
                        control.DisplayHandler?.OnFullscreenModeChange(control, target, value);
                },
                Icons = (native, urls) =>
                {
                    if (!IsDisposed && FindBrowser(native) is IBrowser target)
                        control.DisplayHandler?.OnFaviconUrlChange(control, target, urls);
                },
                Resize = (native, width, height) => !IsDisposed && FindBrowser(native) is IBrowser target &&
                    control.DisplayHandler?.OnAutoResize(control, target, new Size(width, height)) == true
            };
        }

        private static CefViewport GetViewport(IRenderWebBrowser target)
        {
            var rect = target.GetViewRect();
            var scale = target.GetScreenInfo()?.DeviceScaleFactor ?? 1;
            return new CefViewport(new cef_rect_t { x = rect.X, y = rect.Y, width = Math.Max(1, rect.Width), height = Math.Max(1, rect.Height) },
                scale > 0 && !float.IsInfinity(scale) ? scale : 1);
        }

        private void Paint(IRenderWebBrowser target, bool popup, cef_rect_t[] rectangles, nint pixels, int width, int height)
        {
            if (IsDisposed || rectangles.Length == 0) { return; }
            target.OnPaint(popup ? PaintElementType.Popup : PaintElementType.View, ToRect(DirtyBounds(rectangles)), pixels, width, height);
        }

        private static cef_rect_t DirtyBounds(cef_rect_t[] rectangles)
        {
            var dirty = rectangles[0];
            for (int index = 1; index < rectangles.Length; index++)
            {
                var next = rectangles[index];
                int left = Math.Min(dirty.x, next.x);
                int top = Math.Min(dirty.y, next.y);
                dirty.width = Math.Max(dirty.x + dirty.width, next.x + next.width) - left;
                dirty.height = Math.Max(dirty.y + dirty.height, next.y + next.height) - top;
                dirty.x = left;
                dirty.y = top;
            }
            return dirty;
        }

        private static Rect ToRect(cef_rect_t rect) => new(rect.x, rect.y, rect.width, rect.height);
    }
}
