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
    internal static partial class ControlProbe
    {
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
