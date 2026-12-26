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
