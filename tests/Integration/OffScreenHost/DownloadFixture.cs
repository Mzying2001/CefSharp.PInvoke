#nullable enable
using CefSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class DownloadFixture(string url, string output, Func<bool>? isOnUi = null) : IDownloadHandler
{
    private readonly string origin = new Uri(url).GetLeftPart(UriPartial.Authority);
    private readonly string key = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, Transfer> transfers = new();
    private readonly TaskCompletionSource<bool> denied = Signal<bool>();
    private readonly TaskCompletionSource<bool> allowed = Signal<bool>();
    private static readonly HttpClient Http = new();

    internal async Task<object> VerifyAsync(Func<string, Task> start, Func<string, Task>? click = null)
    {
        if (click != null)
        {
            await click(Url("deny"));
            await Wait(denied.Task, "CanDownload denial");
        }
        var saved = await VerifyTransferAsync("saved", click ?? start, cancel: false);
        if (click != null) { await Wait(allowed.Task, "CanDownload approval"); }
        var cancelled = await VerifyTransferAsync("cancelled", start, cancel: true);
        return new { denied = click != null, saved, cancelled };
    }

    internal async Task VerifyCloseAsync(Func<string, Task> start, Func<Task> close)
    {
        var transfer = Create("close");
        try
        {
            await start(Url("close"));
            using var callback = await Wait(transfer.Before.Task, "deferred download before close");
            await close();
            Check(callback.IsDisposed, "closing releases the deferred download callback");
            Check(!File.Exists(transfer.Path), "a deferred download wrote a file during close");
        }
        finally { await ReleaseAsync("close"); }
    }

    private async Task<object> VerifyTransferAsync(string mode, Func<string, Task> start, bool cancel)
    {
        var transfer = Create(mode);
        try
        {
            await start(Url(mode));
            using var before = await Wait(transfer.Before.Task, "OnBeforeDownload " + mode);
            await Task.Delay(50);
            Check(!before.IsDisposed && !File.Exists(transfer.Path), "Download started before path selection");
            await Task.Run(() => before.Continue(transfer.Path, false));
            Check(before.IsDisposed, "Continue consumes the callback");
            using var update = await Wait(transfer.Active.Task, "OnDownloadUpdated " + mode);
            if (cancel)
            {
                await Task.Run(update.Cancel);
                Check(update.IsDisposed, "Cancel consumes the callback");
            }
            else
            {
                await Task.Run(update.Pause);
                await Wait(transfer.Paused.Task, "paused download");
                await Task.Run(update.Resume);
                await ReleaseAsync(mode);
            }
            var final = await Wait(transfer.Final.Task, "terminal download " + mode, 15);
            Check(final.IsCancelled == cancel && final.IsComplete != cancel, "download terminal state");
            string? hash = null;
            if (cancel)
            {
                await ReleaseAsync(mode);
                var elapsed = Stopwatch.StartNew();
                while (File.Exists(transfer.Path) && elapsed.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(20); }
                Check(!File.Exists(transfer.Path), "cancelled download left a file after cleanup");
            }
            else
            {
                var body = Encoding.ASCII.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("CefSharp download fixture\n", 8192)));
                using var sha256 = SHA256.Create();
                hash = BitConverter.ToString(sha256.ComputeHash(File.ReadAllBytes(transfer.Path))).Replace("-", "");
                Check(hash == BitConverter.ToString(sha256.ComputeHash(body)).Replace("-", "") &&
                    final.ReceivedBytes == body.Length && final.TotalBytes == body.Length && final.PercentComplete == 100 &&
                    final.FullPath == transfer.Path && final.StartTime.HasValue && final.EndTime.HasValue, "download bytes and metadata");
            }
            Check(Volatile.Read(ref transfer.Terminals) == 1 && transfer.BeforeCalls == 1, "Duplicate download callback");
            return new { final.IsComplete, final.IsCancelled, hash, paused = !cancel, checkedThread = isOnUi != null,
                terminalCount = transfer.Terminals };
        }
        finally
        {
            if (!transfer.Final.Task.IsCompleted) { await ReleaseAsync(mode); }
        }
    }

    public bool CanDownload(IWebBrowser control, IBrowser browser, string downloadUrl, string requestMethod)
    {
        Check(isOnUi?.Invoke() != false && browser.Identifier > 0 && requestMethod == "GET", "CanDownload callback");
        if (downloadUrl != Url("deny"))
        {
            if (downloadUrl == Url("saved")) { allowed.TrySetResult(true); }
            return true;
        }
        denied.TrySetResult(true);
        return false;
    }

    public bool OnBeforeDownload(IWebBrowser control, IBrowser browser, DownloadItem downloadItem, IBeforeDownloadCallback callback)
    {
        var transfer = Find(downloadItem);
        if (transfer == null) { callback.Dispose(); return true; }
        Check(downloadItem.SuggestedFileName == "fixture.txt" && downloadItem.MimeType == "text/plain",
            "download filename and MIME type");
        Interlocked.Increment(ref transfer.BeforeCalls);
        if (!transfer.Before.TrySetResult(callback)) { callback.Dispose(); }
        return true;
    }

    public void OnDownloadUpdated(IWebBrowser control, IBrowser browser, DownloadItem downloadItem, IDownloadItemCallback callback)
    {
        var transfer = Find(downloadItem);
        if (transfer != null)
        {
            if (downloadItem.IsPaused) { transfer.Paused.TrySetResult(true); }
            if (downloadItem.IsComplete || downloadItem.IsCancelled || downloadItem.IsInterrupted)
            {
                Interlocked.Increment(ref transfer.Terminals);
                transfer.Final.TrySetResult(downloadItem);
            }
            else if (downloadItem.IsInProgress && downloadItem.ReceivedBytes > 0 &&
                downloadItem.ReceivedBytes < downloadItem.TotalBytes && !string.IsNullOrEmpty(downloadItem.FullPath) &&
                transfer.Active.TrySetResult(callback))
            {
                return;
            }
        }
        callback.Dispose();
    }

    private Transfer? Find(DownloadItem item)
    {
        Check(isOnUi?.Invoke() != false, "download handler UI thread");
        lock (transfers) { return item.IsValid && transfers.TryGetValue(item.OriginalUrl, out var result) ? result : null; }
    }

    private Transfer Create(string mode)
    {
        var transfer = new Transfer(Path.Combine(output, mode + ".txt"));
        lock (transfers) { transfers.Add(Url(mode), transfer); }
        return transfer;
    }

    private string Url(string mode) => origin + "/download?" + key + "-" + mode;
    private async Task ReleaseAsync(string mode)
    {
        using var response = await Wait(Http.GetAsync(origin + "/download-release?" + key + "-" + mode), "release loopback download");
        response.EnsureSuccessStatusCode();
    }

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<T> Wait<T>(Task<T> task, string operation, int timeoutSeconds = 8)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != task) { throw new TimeoutException(operation); }
        return await task;
    }

    private static void Check(bool success, string operation)
    {
        if (!success) { throw new InvalidOperationException(operation); }
    }

    private sealed class Transfer(string path)
    {
        internal int BeforeCalls, Terminals;
        internal string Path { get; } = path;
        internal TaskCompletionSource<IBeforeDownloadCallback> Before { get; } = Signal<IBeforeDownloadCallback>();
        internal TaskCompletionSource<IDownloadItemCallback> Active { get; } = Signal<IDownloadItemCallback>();
        internal TaskCompletionSource<bool> Paused { get; } = Signal<bool>();
        internal TaskCompletionSource<DownloadItem> Final { get; } = Signal<DownloadItem>();
    }
}
