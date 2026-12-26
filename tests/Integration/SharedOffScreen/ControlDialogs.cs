using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        public static async Task VerifyDisplayPermissionsAsync(string url, string output)
        {
            using var view = new CefSharp.OffScreen.ChromiumWebBrowser(url);
            var loaded = await view.WaitForInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!loaded.Success) throw new InvalidOperationException("Permission fixture navigation");
            await WaitForScriptContextAsync(view);
            var results = new List<string>();
            await ControlProbe.PermissionsAsync(view, results);
            File.WriteAllText(Path.Combine(output, "permissions.json"), System.Text.Json.JsonSerializer.Serialize(results));
        }
    }

    internal static partial class ControlProbe
    {
        // Let the owning control close while the application still holds unanswered callbacks.
        private sealed class PendingDialogs : IDialogHandler, IRunFileDialogCallback, IJsDialogHandler, IPermissionHandler
        {
            internal readonly TaskCompletionSource<IFileDialogCallback> FileChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<IJsDialogCallback> Script = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<IMediaAccessCallback> Media = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Dismissals;
            internal bool Selected;

            public bool OnFileDialog(IWebBrowser view, IBrowser browser, CefFileDialogMode mode, string title,
                string path, IReadOnlyCollection<string> filters, IReadOnlyCollection<string> extensions,
                IReadOnlyCollection<string> descriptions, IFileDialogCallback callback) => FileChoice.TrySetResult(callback);

            public void OnFileDialogDismissed(IList<string> paths)
            {
                Selected |= paths?.Count > 0;
                Interlocked.Increment(ref Dismissals);
            }

            public bool OnJSDialog(IWebBrowser view, IBrowser browser, string origin, CefJsDialogType type,
                string message, string initial, IJsDialogCallback callback, ref bool suppress) => Script.TrySetResult(callback);

            public bool OnBeforeUnloadDialog(IWebBrowser view, IBrowser browser, string message, bool reload,
                IJsDialogCallback callback) => false;
            public void OnResetDialogState(IWebBrowser view, IBrowser browser) { }
            public void OnDialogClosed(IWebBrowser view, IBrowser browser) { }

            public bool OnRequestMediaAccessPermission(IWebBrowser view, IBrowser browser, IFrame frame,
                string origin, MediaAccessPermissionType permissions, IMediaAccessCallback callback) => Media.TrySetResult(callback);
            public bool OnShowPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, string origin,
                PermissionRequestType permissions, IPermissionPromptCallback callback) => false;
            public void OnDismissPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, PermissionRequestResult result) { }
            public void Dispose() { }

            internal async Task OpenAsync(IWebBrowser view, int iteration)
            {
                if (iteration == 0)
                {
                    view.PermissionHandler = this;
                    view.ExecuteScriptAsync("navigator.mediaDevices.getUserMedia({audio:true}).then(s => s.getTracks().forEach(t => t.stop()), () => {})");
                    await Media.Task.WaitAsync(Timeout);
                    view.DialogHandler = this;
                    view.GetBrowser().GetHost().RunFileDialog(CefFileDialogMode.Open, "Pending", "", new[] { ".txt" }, this);
                    Require(!(await FileChoice.Task.WaitAsync(Timeout)).IsDisposed, "pending file dialog");
                }
                else
                {
                    view.JsDialogHandler = this;
                    view.ExecuteScriptAsync("prompt('pending')");
                    Require(!(await Script.Task.WaitAsync(Timeout)).IsDisposed, "pending prompt");
                }
            }

            internal async Task ReleaseAsync(int iteration)
            {
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    if (iteration == 0)
                    {
                        Media.Task.Result.Dispose();
                        FileChoice.Task.Result.Dispose();
                        Require(FileChoice.Task.Result.IsDisposed && Dismissals <= 1 && !Selected, "file callback after close");
                    }
                    else
                    {
                        Script.Task.Result.Dispose();
                        Require(Script.Task.Result.IsDisposed, "prompt callback after close");
                    }
                });
            }
        }

        private sealed class Scripts : IJsDialogHandler
        {
            internal int Prompts, Confirms, Unloads, Resets, Closed;
            internal bool Valid = true;

            public bool OnJSDialog(IWebBrowser view, IBrowser browser, string origin, CefJsDialogType type,
                string message, string initial, IJsDialogCallback callback, ref bool suppress)
            {
                Valid &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && !callback.IsDisposed;
                if (type == CefJsDialogType.Prompt && message == "input" && initial == "seed")
                {
                    Prompts++;
                    callback.Continue(true, "answer");
                }
                else
                {
                    if (type == CefJsDialogType.Confirm && message == "cancel") Confirms++;
                    callback.Continue(false);
                }
                Valid &= callback.IsDisposed;
                return true;
            }

            public bool OnBeforeUnloadDialog(IWebBrowser view, IBrowser browser, string message, bool reload,
                IJsDialogCallback callback)
            {
                Valid &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && !reload && !callback.IsDisposed;
                Unloads++;
                callback.Continue(true);
                Valid &= callback.IsDisposed;
                return true;
            }

            public void OnResetDialogState(IWebBrowser view, IBrowser browser) => Resets++;
            public void OnDialogClosed(IWebBrowser view, IBrowser browser) => Closed++;
        }

        private static async Task ScriptsAsync(IWebBrowser view, string url, List<string> results)
        {
            var previous = view.JsDialogHandler;
            var probe = new Scripts();
            view.JsDialogHandler = probe;
            try
            {
                using var tools = view.GetBrowser().GetDevToolsClient();
                var activated = await tools.Runtime.EvaluateAsync(
                    "window.onbeforeunload = e => { e.preventDefault(); e.returnValue = true; }; true", userGesture: true);
                Require(activated.ExceptionDetails == null, "beforeunload registration");
                var response = await view.EvaluateScriptAsync("prompt('input','seed') + confirm('cancel')").WaitAsync(Timeout);
                Require(response.Result is "answerfalse", "dialog results " + response.Result);
                Require((await view.LoadUrlAsync(url + "?approved").WaitAsync(Timeout)).Success, "approved navigation");
                await BrowserScenario.WaitForScriptContextAsync(view);
                Require(probe.Valid && probe.Prompts == 1 && probe.Confirms == 1 && probe.Unloads == 1 &&
                    probe.Resets == 3 && probe.Closed == 3,
                    $"script dialogs {probe.Valid} {probe.Prompts}/{probe.Confirms}/{probe.Unloads}/{probe.Resets}/{probe.Closed}");
                results.Add("dialog.navigation");
            }
            finally { view.JsDialogHandler = previous; }
        }

        private sealed class PdfResult : IPrintToPdfCallback
        {
            internal readonly TaskCompletionSource<(string Path, bool Success, bool Ui)> Done =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Calls;
            private readonly IPrintToPdfCallback inner = new TaskPrintToPdfCallback();
            public bool IsDisposed => inner.IsDisposed;
            public void Dispose() => inner.Dispose();

            public void OnPdfPrintFinished(string path, bool ok)
            {
                Interlocked.Increment(ref Calls);
                inner.OnPdfPrintFinished(path, ok);
                Done.TrySetResult((path, ok, Cef.CurrentlyOnThread(CefThreadIds.TID_UI)));
            }
        }

        private static async Task PdfAsync(IWebBrowser view, List<string> results)
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var host = view.GetBrowser().GetHost();
                foreach (bool success in new[] { true, false })
                {
                    string path = success ? Path.Combine(directory.FullName, "sample.pdf") : directory.FullName;
                    using var callback = new PdfResult();
                    Require(!callback.IsDisposed, "initial PDF callback");
                    host.PrintToPdf(path, new PdfPrintSettings { PageRanges = "1" }, callback);
                    var result = await callback.Done.Task.WaitAsync(Timeout);
                    await Cef.UIThreadTaskFactory.StartNew(() => { });
                    callback.Dispose();
                    Require(result == (path, success, true) && callback.Calls == 1 && callback.IsDisposed &&
                        File.Exists(path) == success, $"PDF {success}: {result}, calls {callback.Calls}, disposed {callback.IsDisposed}");
                    if (success)
                    {
                        string pdf = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));
                        Require(pdf.StartsWith("%PDF-", StringComparison.Ordinal) &&
                            System.Text.RegularExpressions.Regex.Matches(pdf, @"/Type\s*/Page\b").Count == 1, "PDF page count");
                    }
                }
                results.Add("print.pdf");
            }
            finally { directory.Delete(true); }
        }

        private sealed class Permissions : IPermissionHandler
        {
            internal int Requests, Prompts, Dismissals;
            internal bool Valid = true;
            private ulong promptId;

            public bool OnRequestMediaAccessPermission(IWebBrowser view, IBrowser browser, IFrame frame,
                string origin, MediaAccessPermissionType permissions, IMediaAccessCallback callback)
            {
                Valid &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && frame.IsMain &&
                    origin.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) &&
                    permissions == MediaAccessPermissionType.AudioCapture;
                if (++Requests == 1) callback.Continue(MediaAccessPermissionType.AudioCapture);
                else callback.Cancel();
                return true;
            }

            public bool OnShowPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, string origin,
                PermissionRequestType permissions, IPermissionPromptCallback callback)
            {
                Valid &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && permissions == PermissionRequestType.Geolocation &&
                    origin.StartsWith("http://127.0.0.1:", StringComparison.Ordinal);
                promptId = id;
                Prompts++;
                callback.Continue(PermissionRequestResult.Deny);
                return true;
            }

            public void OnDismissPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, PermissionRequestResult result)
            {
                Valid &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && id == promptId && result == PermissionRequestResult.Deny;
                Dismissals++;
            }
        }

        internal static async Task PermissionsAsync(IWebBrowser view, List<string> results)
        {
            var previous = view.PermissionHandler;
            var probe = new Permissions();
            view.PermissionHandler = probe;
            try
            {
                var response = await view.EvaluateScriptAsPromiseAsync("""
                    async function request() {
                        try {
                            const stream = await navigator.mediaDevices.getUserMedia({audio:true});
                            const [track] = stream.getAudioTracks();
                            const state = track.readyState;
                            track.stop();
                            return state + "-" + track.readyState;
                        } catch (e) { return e.name; }
                    }
                    const allowed = await request();
                    const denied = await request();
                    const code = await new Promise(resolve =>
                        navigator.geolocation.getCurrentPosition(() => resolve(0), e => resolve(e.code), {timeout: 5000}));
                    return allowed + ":" + denied + ":" + code;
                    """, Timeout);
                await Cef.UIThreadTaskFactory.StartNew(() => { });
                // Chromium denies geolocation without prompting on headless Ozone.
                bool headless = OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
                int expected = headless ? 0 : 1;
                Require(response.Result is "live-ended:NotAllowedError:1" && probe.Valid &&
                    probe.Requests == 2 && probe.Prompts == expected && probe.Dismissals == expected,
                    $"permissions {response.Result} {probe.Valid} {probe.Requests}/{probe.Prompts}/{probe.Dismissals}");
                results.Add("permission.requests");
                if (!headless) results.Add("permission.prompt");
            }
            finally { view.PermissionHandler = previous; }
        }

        private sealed class Selection(List<string> files) : IDialogHandler, IRunFileDialogCallback
        {
            internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Opened, Closed;
            internal Task<bool> Answer;

            public bool OnFileDialog(IWebBrowser view, IBrowser browser, CefFileDialogMode mode, string title,
                string path, IReadOnlyCollection<string> filters, IReadOnlyCollection<string> extensions,
                IReadOnlyCollection<string> descriptions, IFileDialogCallback callback)
            {
                Interlocked.Increment(ref Opened);
                bool valid = Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && mode == CefFileDialogMode.OpenMultiple &&
                    !callback.IsDisposed;
                Answer = Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    if (files.Count == 0) callback.Cancel();
                    else callback.Continue(files);
                    return valid && callback.IsDisposed;
                });
                return true;
            }

            public void OnFileDialogDismissed(IList<string> paths)
            {
                Interlocked.Increment(ref Closed);
                Done.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && (paths ?? Array.Empty<string>()).SequenceEqual(files));
            }

            public void Dispose() { }
        }

        private static async Task FilesAsync(IWebBrowser view, List<string> results)
        {
            var directory = Directory.CreateTempSubdirectory();
            var original = view.DialogHandler;
            try
            {
                var paths = new List<string> { Path.Combine(directory.FullName, "b.txt"), Path.Combine(directory.FullName, "a.txt") };
                foreach (string path in paths) File.WriteAllText(path, "fixture");
                foreach (var files in new[] { paths, new List<string>() })
                {
                    var selection = new Selection(files);
                    view.DialogHandler = selection;
                    view.GetBrowser().GetHost().RunFileDialog(CefFileDialogMode.OpenMultiple, "Files", "", new[] { ".txt" }, selection);
                    Require(await selection.Done.Task.WaitAsync(Timeout) && await selection.Answer.WaitAsync(Timeout) &&
                        selection.Opened == 1 && selection.Closed == 1, "file selection " + files.Count);
                }
                results.Add("dialog.selection");
            }
            finally
            {
                view.DialogHandler = original;
                directory.Delete(true);
            }
        }
    }
}
