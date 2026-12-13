using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed class RuntimeDownloads(IWebBrowser? control, Func<IDownloadHandler?> handler, Func<Action, Task> post,
        Func<nint, IBrowser?>? findBrowser = null)
    {
        // Download state is owned by the CEF UI thread.
        private readonly Dictionary<int, Download> downloads = new();

        internal CefDownloadCallbacks Callbacks => new(CanDownload, BeforeDownload, Updated, Close);

        private bool CanDownload(nint browser, string url, string method) =>
            WithBrowser(browser, (current, target) => current.CanDownload(control, target, url, method), true);

        private bool BeforeDownload(nint browser, nint nativeItem, string name, nint nativeCallback)
        {
            return WithBrowser(browser, (current, target) =>
            {
                var item = Snapshot(nativeItem);
                item.SuggestedFileName = name;
                if (!item.IsValid) { return false; }
                var download = GetDownload(browser, item.Id);
                download.Before?.Release();
                var callback = new BeforeCallback(this, nativeCallback);
                download.Before = callback;
                bool handled = false;
                try
                {
                    handled = current.OnBeforeDownload(control, target, item, callback);
                    return handled;
                }
                finally
                {
                    if (!handled)
                    {
                        callback.Release();
                        download.Before = null;
                        if (download.Control == null) { downloads.Remove(item.Id); }
                    }
                }
            }, false);
        }

        private void Updated(nint browser, nint nativeItem, nint nativeCallback)
        {
            var item = Snapshot(nativeItem);
            if (!item.IsValid) { return; }
            // CEF can resume interrupted downloads through the same download item callback.
            bool terminal = item.IsComplete || item.IsCancelled;
            try
            {
                WithBrowser(browser, (current, target) =>
                {
                    var download = GetDownload(browser, item.Id);
                    var replacement = CefReference.Retain(nativeCallback);
                    Interlocked.Exchange(ref download.Control, replacement)?.Dispose();
                    current.OnDownloadUpdated(control, target, item, new ItemCallback(this, download));
                    return true;
                }, false);
            }
            finally
            {
                if (terminal && downloads.TryGetValue(item.Id, out var download))
                {
                    downloads.Remove(item.Id);
                    download.Dispose();
                }
            }
        }

        private Download GetDownload(nint browser, int id)
        {
            if (!downloads.TryGetValue(id, out var download))
            {
                download = new Download(CefBrowser.Identifier(browser));
                downloads.Add(id, download);
            }
            return download;
        }

        private bool WithBrowser(nint browser, Func<IDownloadHandler, IBrowser, bool> invoke, bool fallback)
        {
            var current = handler();
            if (current == null || browser == 0) { return fallback; }
            var existing = findBrowser?.Invoke(browser);
            using var scoped = existing == null ? new RequestBrowserView(browser) : null;
            return invoke(current, existing ?? scoped!);
        }

        private void Close(int browserId)
        {
            foreach (int id in downloads.Where(entry => entry.Value.BrowserId == browserId).Select(entry => entry.Key).ToArray())
            {
                var download = downloads[id];
                downloads.Remove(id);
                download.Dispose();
            }
        }

        private void Dispatch(Action run)
        {
            async Task Execute()
            {
                if (NativeMethods.cef_currently_on(cef_thread_id_t.TID_UI) != 0) { run(); }
                else { await post(run).ConfigureAwait(false); }
            }
            _ = Execute().ContinueWith(task => CefCallbackObject.Report("download callback", 0, task.Exception!),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private sealed class Download(int browserId) : IDisposable
        {
            internal int BrowserId { get; } = browserId;
            internal BeforeCallback? Before;
            internal CefReference? Control;
            public void Dispose()
            {
                Before?.Release();
                Interlocked.Exchange(ref Control, null)?.Dispose();
            }
        }

        private sealed unsafe class BeforeCallback(RuntimeDownloads owner, nint pointer) : IBeforeDownloadCallback
        {
            private CefReference? native = CefReference.Retain(pointer);
            private int consumed;
            public bool IsDisposed => Volatile.Read(ref consumed) != 0 || Volatile.Read(ref native) == null;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref consumed, 1) == 0) { Release(); }
            }
            internal void Release() => Interlocked.Exchange(ref native, null)?.Dispose();

            public void Continue(string downloadPath, bool showDialog)
            {
                if (IsDisposed || Interlocked.Exchange(ref consumed, 1) != 0)
                {
                    throw new ObjectDisposedException(nameof(IBeforeDownloadCallback));
                }
                owner.Dispatch(() =>
                {
                    using var callback = Interlocked.Exchange(ref native, null);
                    callback?.Use(self => MessageHeaders.WithString(downloadPath ?? string.Empty, path =>
                    {
                        ((cef_before_download_callback_t*)self)->cont_fn(self, path, showDialog ? 1 : 0);
                        return 0;
                    }));
                });
            }
        }

        private sealed unsafe class ItemCallback(RuntimeDownloads owner, Download download) : IDownloadItemCallback
        {
            private int disposed;
            public bool IsDisposed => Volatile.Read(ref disposed) != 0 || Volatile.Read(ref download.Control) == null;
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public void Cancel() => Invoke((self, callback) => callback->cancel_fn(self), true);
            public void Pause() => Invoke((self, callback) => callback->pause_fn(self));
            public void Resume() => Invoke((self, callback) => callback->resume_fn(self));

            private delegate void ActionOnItem(nint self, cef_download_item_callback_t* callback);
            private void Invoke(ActionOnItem action, bool consume = false)
            {
                if (IsDisposed || (consume && Interlocked.Exchange(ref disposed, 1) != 0))
                {
                    throw new ObjectDisposedException(nameof(IDownloadItemCallback));
                }
                owner.Dispatch(() => download.Control?.TryUse(self =>
                {
                    action(self, (cef_download_item_callback_t*)self);
                    return 0;
                }, out _));
            }
        }

        private static unsafe DownloadItem Snapshot(nint self)
        {
            var native = (cef_download_item_t*)self;
            if (native->is_valid_fn(self) == 0) { return new DownloadItem(); }
            return new DownloadItem
            {
                IsValid = true,
                IsInProgress = native->is_in_progress_fn(self) != 0,
                IsComplete = native->is_complete_fn(self) != 0,
                IsCancelled = native->is_canceled_fn(self) != 0,
                IsPaused = native->is_paused_fn(self) != 0,
                IsInterrupted = native->is_interrupted_fn(self) != 0,
                InterruptReason = (DownloadInterruptReason)native->get_interrupt_reason_fn(self),
                CurrentSpeed = native->get_current_speed_fn(self),
                PercentComplete = native->get_percent_complete_fn(self),
                TotalBytes = native->get_total_bytes_fn(self),
                ReceivedBytes = native->get_received_bytes_fn(self),
                StartTime = Time(native->get_start_time_fn(self)),
                EndTime = Time(native->get_end_time_fn(self)),
                FullPath = CefStrings.TakeUserFree(native->get_full_path_fn(self)),
                Id = unchecked((int)native->get_id_fn(self)),
                Url = CefStrings.TakeUserFree(native->get_url_fn(self)),
                OriginalUrl = CefStrings.TakeUserFree(native->get_original_url_fn(self)),
                SuggestedFileName = CefStrings.TakeUserFree(native->get_suggested_file_name_fn(self)),
                ContentDisposition = CefStrings.TakeUserFree(native->get_content_disposition_fn(self)),
                MimeType = CefStrings.TakeUserFree(native->get_mime_type_fn(self))
            };
        }

        private static DateTime? Time(cef_basetime_t time) =>
            time.val == 0 ? (DateTime?)null : DateTime.FromFileTimeUtc(checked(time.val * 10));
    }
}
