using Backend.Cef.Interop;
using Backend.Cef;
using CefSharp.Callback;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed class RuntimeBrowserHost(RuntimeBrowser browser, bool windowless) : IBrowserHost
    {
        private int nextDevToolsMessageId;
        public bool IsDisposed => browser.IsDisposed;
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

        public void Dispose() { }

        public unsafe void CloseBrowser(bool forceClose)
        {
            if (forceClose) { Cef.Observe(browser.RequestClose()); }
            else { Queue((host, self) => host->close_browser_fn(self, 0)); }
        }

        public unsafe bool TryCloseBrowser() => Read((host, self) => host->try_close_browser_fn(self) != 0);
        public unsafe IntPtr GetWindowHandle() => Read((host, self) => host->get_window_handle_fn(self));
        public unsafe IntPtr GetOpenerWindowHandle() => Read((host, self) => host->get_opener_window_handle_fn(self));
        public unsafe void SetFocus(bool focus) => Queue((host, self) => host->set_focus_fn(self, focus ? 1 : 0));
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

        public void AddWordToDictionary(string word) => throw new NotSupportedException();
        public void CloseDevTools() => throw new NotSupportedException();
        public unsafe bool SendDevToolsMessage(string message)
        {
            var bytes = Encoding.UTF8.GetBytes(message);
            return Read((host, self) =>
            {
                fixed (byte* data = bytes) { return host->send_dev_tools_message_fn(self, (nint)data, (nuint)bytes.Length) != 0; }
            });
        }

        public int ExecuteDevToolsMethod(int id, string method, string parameters)
        {
            if (!Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { return 0; }
            if (id == 0) { id = GetNextDevToolsMessageId(); }
            if (string.IsNullOrEmpty(method) || method.IndexOfAny(new[] { '"', '\\', '\n', '\r', '\t' }) >= 0)
            {
                throw new ArgumentException("Invalid DevTools method name.", nameof(method));
            }
            string arguments = string.IsNullOrWhiteSpace(parameters) ? "{}" : parameters;
            return SendDevToolsMessage("{\"id\":" + id.ToString(CultureInfo.InvariantCulture) +
                ",\"method\":\"" + method + "\",\"params\":" + arguments + "}") ? id : 0;
        }

        public unsafe int ExecuteDevToolsMethod(int id, string method, IDictionary<string, object> parameters)
        {
            if (!Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { return 0; }
            using var arguments = parameters == null ? null : DevToolsDictionary.Create(parameters);
            return Read((host, self) =>
            {
                fixed (char* chars = method)
                {
                    var name = CefStrings.Borrow(chars, method.Length);
                    if (arguments == null) { return host->execute_dev_tools_method_fn(self, id, (nint)(&name), 0); }
                    nint methodName = (nint)(&name);
                    return arguments.Use(pointer =>
                    {
                        CefReference.AddRef(pointer);
                        return host->execute_dev_tools_method_fn(self, id, methodName, pointer);
                    });
                }
            });
        }

        public int GetNextDevToolsMessageId() => Interlocked.Increment(ref nextDevToolsMessageId);

        public IRegistration AddDevToolsMessageObserver(IDevToolsMessageObserver observer) =>
            QueryAsync(() => RuntimeDevToolsRegistration.Register(browser, observer)).GetAwaiter().GetResult();
        public void DragTargetDragEnter(IDragData data, MouseEvent mouseEvent, DragOperationsMask allowedOps) => throw new NotSupportedException();
        public void DragTargetDragOver(MouseEvent mouseEvent, DragOperationsMask allowedOps) => throw new NotSupportedException();
        public void DragTargetDragDrop(MouseEvent mouseEvent) => throw new NotSupportedException();
        public void DragSourceEndedAt(int x, int y, DragOperationsMask operation) => throw new NotSupportedException();
        public void DragTargetDragLeave() => throw new NotSupportedException();
        public void DragSourceSystemDragEnded() => throw new NotSupportedException();
        public void Find(string searchText, bool forward, bool matchCase, bool findNext) => throw new NotSupportedException();
        public void ImeSetComposition(string text, CompositionUnderline[] underlines, Range? replacementRange, Range? selectionRange) =>
            throw new NotSupportedException();
        public void ImeCommitText(string text, Range? replacementRange, int relativeCursorPos) => throw new NotSupportedException();
        public void ImeFinishComposingText(bool keepSelection) => throw new NotSupportedException();
        public void ImeCancelComposition() => throw new NotSupportedException();
        public void Print() => throw new NotSupportedException();
        public void PrintToPdf(string path, PdfPrintSettings settings, IPrintToPdfCallback callback) => throw new NotSupportedException();
        public void ReplaceMisspelling(string word) => throw new NotSupportedException();
        public void RunFileDialog(CefFileDialogMode mode, string title, string defaultFilePath, IList<string> acceptFilters,
            IRunFileDialogCallback callback) => throw new NotSupportedException();
        public void SendExternalBeginFrame() => throw new NotSupportedException();
        public void SendKeyEvent(KeyEvent value) => throw new NotSupportedException();
        public void SendKeyEvent(int message, int wParam, int lParam) => throw new NotSupportedException();
        public void SendTouchEvent(TouchEvent value) => throw new NotSupportedException();
        public void SetAccessibilityState(CefState state) => throw new NotSupportedException();
        public void SetAutoResizeEnabled(bool enabled, Size minSize, Size maxSize) => throw new NotSupportedException();
        public void ShowDevTools(IWindowInfo windowInfo, int inspectElementAtX, int inspectElementAtY) => throw new NotSupportedException();
        public unsafe void StartDownload(string url) => Queue((_, self) => CefBrowser.StartDownload(self, url ?? string.Empty));
        public void StopFinding(bool clearSelection) => throw new NotSupportedException();
        public void GetNavigationEntries(INavigationEntryVisitor visitor, bool currentOnly) => throw new NotSupportedException();
        public unsafe NavigationEntry? GetVisibleNavigationEntry() => Read((host, self) =>
        {
            nint pointer = host->get_visible_navigation_entry_fn(self);
            if (pointer == 0) { return null; }
            using var entry = CefReference.Take(pointer);
            var native = (cef_navigation_entry_t*)pointer;
            if (native->is_valid_fn(pointer) == 0) { return null; }
            long microseconds = native->get_completion_time_fn(pointer).val;
            var completionTime = microseconds > 0 ? DateTime.FromFileTimeUtc(checked(microseconds * 10)) : DateTime.MinValue;
            return new NavigationEntry(true, completionTime, CefStrings.TakeUserFree(native->get_display_url_fn(pointer)),
                native->get_http_status_code_fn(pointer), CefStrings.TakeUserFree(native->get_original_url_fn(pointer)),
                CefStrings.TakeUserFree(native->get_title_fn(pointer)), (TransitionType)native->get_transition_type_fn(pointer),
                CefStrings.TakeUserFree(native->get_url_fn(pointer)), native->has_post_data_fn(pointer) != 0, true, null);
        });
        public bool CanExecuteChromeCommand(int commandId) => throw new NotSupportedException();
        public void ExecuteChromeCommand(int commandId, WindowOpenDisposition disposition) => throw new NotSupportedException();

        private async Task<T> QueryAsync<T>(Func<T> query)
        {
            T result = default!;
            await browser.Post(() => result = query()).ConfigureAwait(false);
            return result;
        }

        private unsafe delegate T HostRead<T>(cef_browser_host_t* host, nint self);
        private unsafe delegate void HostAction(cef_browser_host_t* host, nint self);
        private unsafe T Read<T>(HostRead<T> operation) => browser.UseHost(self => operation((cef_browser_host_t*)self, self));
        private unsafe void Queue(HostAction operation) => browser.Queue(() => Read((host, self) =>
        {
            operation(host, self);
            return 0;
        }));
    }
}
