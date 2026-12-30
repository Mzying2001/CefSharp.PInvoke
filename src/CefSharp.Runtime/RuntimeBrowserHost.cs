using Backend.Cef.Interop;
using Backend.Cef;
using CefSharp.Callback;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed partial class RuntimeBrowserHost(RuntimeBrowser browser, bool windowless) : IBrowserHost
    {
        private int nextDevToolsMessageId;
        internal event Action<int>? DevToolsSubmitted;
        private int disposed;
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;
        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);
        public bool WindowRenderingDisabled { get; } = windowless;
        public unsafe bool IsAudioMuted => Read((host, self) => host->is_audio_muted_fn(self) != 0);
        public unsafe bool HasDevTools => Read((host, self) => host->has_dev_tools_fn(self) != 0);
        public unsafe IRequestContext RequestContext => Read((host, self) =>
            new RequestContext(browser.ContextReferences, host->get_request_context_fn(self)));

        public unsafe int WindowlessFrameRate
        {
            get => Read((host, self) => host->get_windowless_frame_rate_fn(self));
            set => Queue((host, self) => host->set_windowless_frame_rate_fn(self, value));
        }

        public void Dispose() => Interlocked.Exchange(ref disposed, 1);

        public void CloseBrowser(bool forceClose)
        {
            ThrowIfDisposed();
            browser.CloseBrowser(forceClose);
        }

        public unsafe bool TryCloseBrowser() => Read((host, self) => host->try_close_browser_fn(self) != 0);
        public unsafe IntPtr GetWindowHandle() => Read((host, self) => (nint)host->get_window_handle_fn(self));
        public unsafe IntPtr GetOpenerWindowHandle() => Read((host, self) => (nint)host->get_opener_window_handle_fn(self));
        public unsafe void SetFocus(bool focus)
        {
#if CEF_WINDOWS
            if (WindowRenderingDisabled && !IsDisposed) { TrackImeFocus(focus); }
#endif
            Queue((host, self) => host->set_focus_fn(self, focus ? 1 : 0));
        }
        public void SendFocusEvent(bool focus) => SetFocus(focus);
        public unsafe void WasResized() => Queue((host, self) => host->was_resized_fn(self));
        public unsafe void WasHidden(bool hidden) => Queue((host, self) => host->was_hidden_fn(self, hidden ? 1 : 0));
        public unsafe void NotifyScreenInfoChanged() => Queue((host, self) => host->notify_screen_info_changed_fn(self));
        public unsafe void NotifyMoveOrResizeStarted() => Queue((host, self) => host->notify_move_or_resize_started_fn(self));
        public unsafe void Invalidate(PaintElementType type) => Queue((host, self) => host->invalidate_fn(self, (cef_paint_element_type_t)type));
        public unsafe void SendCaptureLostEvent() => Queue((host, self) => host->send_capture_lost_event_fn(self));
        public unsafe void SetAudioMuted(bool mute) => Queue((host, self) => host->set_audio_muted_fn(self, mute ? 1 : 0));
        public unsafe void SetZoomLevel(double level) => Queue((host, self) => host->set_zoom_level_fn(self, level));
        public double GetZoomLevel() => GetZoomLevelAsync().GetAwaiter().GetResult();
        public Task<double> GetZoomLevelAsync() => QueryAsync(ReadZoomLevel);
        private unsafe double ReadZoomLevel() => Read((host, self) => host->get_zoom_level_fn(self));

        public unsafe void SendMouseMoveEvent(MouseEvent value, bool mouseLeave) => Queue((host, self) =>
        {
            var mouse = Mouse(value);
            host->send_mouse_move_event_fn(self, (nint)(&mouse), mouseLeave ? 1 : 0);
        });

        public unsafe void SendMouseClickEvent(MouseEvent value, MouseButtonType type, bool mouseUp, int clickCount) => Queue((host, self) =>
        {
            var mouse = Mouse(value);
            host->send_mouse_click_event_fn(self, (nint)(&mouse), (cef_mouse_button_type_t)type, mouseUp ? 1 : 0, clickCount);
        });

        public unsafe void SendMouseWheelEvent(MouseEvent value, int deltaX, int deltaY) => Queue((host, self) =>
        {
            var mouse = Mouse(value);
            host->send_mouse_wheel_event_fn(self, (nint)(&mouse), deltaX, deltaY);
        });

        private static cef_mouse_event_t Mouse(MouseEvent value) =>
            new() { x = value.X, y = value.Y, modifiers = (uint)value.Modifiers };

        public unsafe void AddWordToDictionary(string word) => Queue((host, self) =>
        {
            fixed (char* buffer = word)
            {
                var value = CefStrings.Borrow(buffer, word?.Length ?? 0);
                host->add_word_to_dictionary_fn(self, (nint)(&value));
            }
        });
        public unsafe void CloseDevTools() =>
            Queue((host, self) => host->close_dev_tools_fn(self));
        public bool SendDevToolsMessage(string messageAsJson)
        {
            RequireDevToolsUiThread(nameof(SendDevToolsMessage));
            if (string.IsNullOrEmpty(messageAsJson)) { throw new ArgumentNullException(nameof(messageAsJson)); }
            return browser.UseHost(host => CefDevTools.Send(host, messageAsJson));
        }

        public int ExecuteDevToolsMethod(int id, string method, string parameters)
        {
            RequireDevToolsUiThread(nameof(ExecuteDevToolsMethod));
            using var arguments = CefDevTools.ParseArguments(parameters);
            return ExecuteDevTools(id, method, arguments);
        }

        public int ExecuteDevToolsMethod(int id, string method, IDictionary<string, object> parameters)
        {
            RequireDevToolsUiThread(nameof(ExecuteDevToolsMethod));
            using var arguments = parameters == null ? null : DevToolsDictionary.Create(parameters);
            return ExecuteDevTools(id, method, arguments);
        }

        private int ExecuteDevTools(int id, string method, CefReference? arguments)
        {
            int submitted = browser.UseHost(host => CefDevTools.Execute(host, id, method, arguments));
            if (submitted != 0) { DevToolsSubmitted?.Invoke(submitted); }
            return submitted;
        }

        private void RequireDevToolsUiThread(string method)
        {
            if (IsDisposed) { throw new ObjectDisposedException(nameof(IBrowser)); }
            if (CefDevTools.IsOnUiThread) { return; }
            throw new Exception(method + " must be called on the CEF UI Thread, by default this is different " +
                "to your applications UI Thread. You can use Cef.UIThreadTaskFactory to execute code on the CEF UI Thread. " +
                "IBrowserProcessHandler.OnContextInitialized/IRequestContextHandler.OnRequestContextInitialized/" +
                "ILifeSpanHandler.OnAfterCreated are called directly on the CEF UI Thread.");
        }

        public int GetNextDevToolsMessageId() => Interlocked.Increment(ref nextDevToolsMessageId);

        public IRegistration AddDevToolsMessageObserver(IDevToolsMessageObserver observer) =>
            QueryAsync(() => new RuntimeDevToolsRegistration(browser, this, observer)).GetAwaiter().GetResult();
        public unsafe void Find(string searchText, bool forward, bool matchCase, bool findNext) => Queue((host, self) =>
        {
            fixed (char* buffer = searchText)
            {
                var value = CefStrings.Borrow(buffer, searchText?.Length ?? 0);
                host->find_fn(self, (nint)(&value), forward ? 1 : 0, matchCase ? 1 : 0, findNext ? 1 : 0);
            }
        });
        public unsafe void Print() =>
            Queue((host, self) => host->print_fn(self));
        private delegate void PdfCallback(nint self, nint path, int ok);
        private static readonly PdfCallback PdfFinished = OnPdfFinished;

        private static unsafe void OnPdfFinished(nint self, nint path, int ok) =>
            CefCallbackObject.Invoke<IPrintToPdfCallback, int>(self, "pdf finished", 0, callback =>
            {
                callback.OnPdfPrintFinished(CefStrings.Read((cef_string_utf16_t*)path), ok != 0);
                return 0;
            }, 0);

        public unsafe void PrintToPdf(string path, PdfPrintSettings settings, IPrintToPdfCallback callback)
        {
            ArgumentNullException.ThrowIfNull(path);
            settings ??= new PdfPrintSettings();
            var options = new cef_pdf_print_settings_t
            {
                size = (nuint)sizeof(cef_pdf_print_settings_t),
                landscape = settings.Landscape ? 1 : 0,
                print_background = settings.PrintBackground ? 1 : 0,
                scale = settings.Scale, paper_width = settings.PaperWidth, paper_height = settings.PaperHeight,
                prefer_css_page_size = settings.PreferCssPageSize ? 1 : 0,
                margin_type = (cef_pdf_print_margin_type_t)settings.MarginType,
                margin_left = settings.MarginLeft, margin_top = settings.MarginTop,
                margin_right = settings.MarginRight, margin_bottom = settings.MarginBottom,
                display_header_footer = settings.DisplayHeaderFooter ? 1 : 0
            };
            string ranges = settings.PageRanges ?? "", header = settings.HeaderTemplate ?? "", footer = settings.FooterTemplate ?? "";
            Read((host, self) =>
            {
                fixed (char* file = path, pages = ranges, top = header, bottom = footer)
                {
                    var destination = CefStrings.Borrow(file, path.Length);
                    var native = options;
                    native.page_ranges = CefStrings.Borrow(pages, ranges.Length);
                    native.header_template = CefStrings.Borrow(top, header.Length);
                    native.footer_template = CefStrings.Borrow(bottom, footer.Length);
                    nint result = 0;
                    if (callback != null)
                    {
                        result = CefCallbackObject.Create<cef_pdf_print_callback_t>(callback);
                        ((cef_pdf_print_callback_t*)result)->on_pdf_print_finished = Marshal.GetFunctionPointerForDelegate(PdfFinished);
                    }
                    host->print_to_pdf_fn(self, (nint)(&destination), (nint)(&native), result);
                    return 0;
                }
            });
        }
        public unsafe void ReplaceMisspelling(string word) => Queue((host, self) =>
        {
            fixed (char* buffer = word)
            {
                var value = CefStrings.Borrow(buffer, word?.Length ?? 0);
                host->replace_misspelling_fn(self, (nint)(&value));
            }
        });
        public unsafe void SendExternalBeginFrame() => Queue((host, self) => host->send_external_begin_frame_fn(self));
        public unsafe void SendTouchEvent(TouchEvent value) => Queue((host, self) =>
        {
            var touch = new cef_touch_event_t
            {
                id = value.Id, x = value.X, y = value.Y, radius_x = value.RadiusX, radius_y = value.RadiusY,
                rotation_angle = value.RotationAngle, pressure = value.Pressure, modifiers = (uint)value.Modifiers,
                type = (cef_touch_event_type_t)value.Type, pointer_type = (cef_pointer_type_t)value.PointerType
            };
            host->send_touch_event_fn(self, (nint)(&touch));
        });
        public unsafe void SetAccessibilityState(CefState state) =>
            Queue((host, self) => host->set_accessibility_state_fn(self, (cef_state_t)state));
        public unsafe void SetAutoResizeEnabled(bool enabled, Size minSize, Size maxSize) => Queue((host, self) =>
        {
            var min = new cef_size_t { width = minSize.Width, height = minSize.Height };
            var max = new cef_size_t { width = maxSize.Width, height = maxSize.Height };
            host->set_auto_resize_enabled_fn(self, enabled ? 1 : 0, (nint)(&min), (nint)(&max));
        });
        public unsafe void ShowDevTools(IWindowInfo windowInfo, int inspectElementAtX, int inspectElementAtY)
        {
            if (windowInfo == null)
            {
                windowInfo = new WindowInfo();
#if CEF_WINDOWS
                windowInfo.SetAsPopup(IntPtr.Zero, "DevTools");
#endif
            }
            var configuration = new cef_window_info_t
            {
                size = (nuint)sizeof(cef_window_info_t),
#if CEF_WINDOWS
                parent_window = windowInfo.ParentWindowHandle, style = windowInfo.Style, ex_style = windowInfo.ExStyle,
#endif
                bounds = new cef_rect_t { x = windowInfo.X, y = windowInfo.Y, width = windowInfo.Width, height = windowInfo.Height },
                runtime_style = (cef_runtime_style_t)windowInfo.RuntimeStyle
            };
            string title = windowInfo.WindowName ?? "";
            Queue((host, self) =>
            {
                fixed (char* name = title)
                {
                    var window = configuration;
#if CEF_WINDOWS
                    window.window_name = CefStrings.Borrow(name, title.Length);
#endif
                    var settings = new cef_browser_settings_t { size = (nuint)sizeof(cef_browser_settings_t) };
                    var point = new cef_point_t { x = inspectElementAtX, y = inspectElementAtY };
                    host->show_dev_tools_fn(self, (nint)(&window), host->get_client_fn(self), (nint)(&settings), (nint)(&point));
                }
            });
        }
        public unsafe void StartDownload(string url) => Queue((_, self) => CefBrowser.StartDownload(self, url ?? string.Empty));
        public unsafe void StopFinding(bool clearSelection) =>
            Queue((host, self) => host->stop_finding_fn(self, clearSelection ? 1 : 0));
        private delegate int EntryCallback(nint self, nint entry, int current, int index, int total);
        private static readonly EntryCallback VisitEntry = (self, entry, current, index, total) =>
        {
            using var owned = CefReference.Take(entry);
            return CefCallbackObject.Invoke<INavigationEntryVisitor, int>(self, "navigation entry", index, visitor =>
                Snapshot(entry, current != 0) is NavigationEntry item && visitor.Visit(item, current != 0, index, total) ? 1 : 0, 0);
        };

        public unsafe void GetNavigationEntries(INavigationEntryVisitor visitor, bool currentOnly)
        {
            ArgumentNullException.ThrowIfNull(visitor);
            Read((host, self) =>
            {
                nint callback = CefCallbackObject.Create<cef_navigation_entry_visitor_t>(visitor);
                ((cef_navigation_entry_visitor_t*)callback)->visit = Marshal.GetFunctionPointerForDelegate(VisitEntry);
                host->get_navigation_entries_fn(self, callback, currentOnly ? 1 : 0);
                return 0;
            });
        }
        public unsafe NavigationEntry? GetVisibleNavigationEntry() => Read((host, self) =>
        {
            nint pointer = host->get_visible_navigation_entry_fn(self);
            if (pointer == 0) { return null; }
            using var entry = CefReference.Take(pointer);
            return Snapshot(pointer, true);
        });

        private static unsafe NavigationEntry? Snapshot(nint pointer, bool current)
        {
            var native = (cef_navigation_entry_t*)pointer;
            if (native->is_valid_fn(pointer) == 0) { return null; }
            long microseconds = native->get_completion_time_fn(pointer).val;
            var completionTime = microseconds > 0 ? DateTime.FromFileTimeUtc(checked(microseconds * 10)) : DateTime.MinValue;
            return new NavigationEntry(true, completionTime, CefStrings.TakeUserFree(native->get_display_url_fn(pointer)),
                native->get_http_status_code_fn(pointer), CefStrings.TakeUserFree(native->get_original_url_fn(pointer)),
                CefStrings.TakeUserFree(native->get_title_fn(pointer)), (TransitionType)native->get_transition_type_fn(pointer),
                CefStrings.TakeUserFree(native->get_url_fn(pointer)), native->has_post_data_fn(pointer) != 0, current, null);
        }
        public unsafe bool CanExecuteChromeCommand(int commandId) =>
            Read((host, self) => host->can_execute_chrome_command_fn(self, commandId) != 0);
        public unsafe void ExecuteChromeCommand(int commandId, WindowOpenDisposition disposition) =>
            Queue((host, self) => host->execute_chrome_command_fn(self, commandId, (cef_window_open_disposition_t)disposition));

        private async Task<T> QueryAsync<T>(Func<T> query)
        {
            ThrowIfDisposed();
            T result = default!;
            await browser.Post(() => result = query()).ConfigureAwait(false);
            return result;
        }

        private unsafe delegate T HostRead<T>(cef_browser_host_t* host, nint self);
        private unsafe delegate void HostAction(cef_browser_host_t* host, nint self);
        private unsafe T Read<T>(HostRead<T> operation)
        {
            ThrowIfDisposed();
            return browser.UseHost(self => operation((cef_browser_host_t*)self, self));
        }

        private unsafe void Queue(HostAction operation)
        {
            ThrowIfDisposed();
            browser.Queue(() => browser.UseHost(self =>
            {
                operation((cef_browser_host_t*)self, self);
                return 0;
            }));
        }
    }
}
