using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static async Task VerifyInteractionsAsync(IWebBrowser browser)
        {
            using (var data = DragData.Create())
            {
                data.FragmentText = "Drag 内容";
                data.FragmentHtml = "<b>Drag</b>";
                data.LinkUrl = "https://example.test/drag";
                data.LinkTitle = "Drag";
                data.AddFile(@"C:\Temp\fixture.txt", "fixture.txt");
                using var copy = data.Clone();
                data.ClearFilenames();
                Require(copy.FragmentText == "Drag 内容" && copy.FragmentHtml == "<b>Drag</b>" &&
                    copy.LinkUrl == "https://example.test/drag" && copy.LinkTitle == "Drag" &&
                    copy.FileNames.Count == 1 && copy.FilePaths.Count == 1 && data.FileNames.Count == 0 &&
                    !copy.IsReadOnly && !copy.HasImage, "drag payload clone and file isolation");
            }
            var previous = (browser.MenuHandler, browser.JsDialogHandler, browser.DialogHandler);
            var probe = new Interactions();
            browser.MenuHandler = probe;
            browser.JsDialogHandler = probe;
            browser.DialogHandler = probe;
            try
            {
                var response = await browser.EvaluateScriptAsync("prompt('input', 'initial')");
                Require(Equals(response.Result, "accepted"), "prompt continuation");
                var host = browser.GetBrowser().GetHost();
                host.RunFileDialog(CefFileDialogMode.Open, "Select", "", new[] { ".txt" }, probe);
                Require(await probe.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10)), "file dialog cancellation");
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
                });
                Require(await probe.Menu.Task.WaitAsync(TimeSpan.FromSeconds(10)), "context menu command and accelerator");
            }
            finally
            {
                (browser.MenuHandler, browser.JsDialogHandler, browser.DialogHandler) = previous;
            }
        }

        private sealed class Interactions : IJsDialogHandler, IDialogHandler, IRunFileDialogCallback, IContextMenuHandler
        {
            internal TaskCompletionSource<bool> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> Menu { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private const CefMenuCommand Command = (CefMenuCommand)26501;

            public bool OnJSDialog(IWebBrowser view, IBrowser browser, string origin, CefJsDialogType type,
                string message, string initial, IJsDialogCallback callback, ref bool suppress)
            {
                callback.Continue(message == "input" && initial == "initial", "accepted");
                return true;
            }
            public bool OnBeforeUnloadDialog(IWebBrowser view, IBrowser browser, string message, bool reload,
                IJsDialogCallback callback) => false;
            public void OnResetDialogState(IWebBrowser view, IBrowser browser) { }
            public void OnDialogClosed(IWebBrowser view, IBrowser browser) { }

            public bool OnFileDialog(IWebBrowser view, IBrowser browser, CefFileDialogMode mode, string title,
                string path, IReadOnlyCollection<string> filters, IReadOnlyCollection<string> extensions,
                IReadOnlyCollection<string> descriptions, IFileDialogCallback callback)
            {
                Cef.UIThreadTaskFactory.StartNew(callback.Cancel);
                return true;
            }
            public void OnFileDialogDismissed(IList<string> paths) => Cancelled.TrySetResult(paths == null || paths.Count == 0);

            public void OnBeforeContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
                IContextMenuParams parameters, IMenuModel model)
            {
                model.Clear();
                model.AddCheckItem(Command, "Example");
                model.SetChecked(Command, true);
                model.SetAccelerator(Command, 65, false, true, false);
            }
            public bool RunContextMenu(IWebBrowser view, IBrowser browser, IFrame frame, IContextMenuParams parameters,
                IMenuModel model, IRunContextMenuCallback callback)
            {
                bool valid = model.Count == 1 && model.GetCommandIdAt(0) == Command &&
                    model.IsCheckedAt(0) && model.GetLabel(Command) == "Example" &&
                    model.GetAcceleratorAt(0, out int key, out _, out bool ctrl, out _) && key == 65 && ctrl;
                callback.Cancel();
                Menu.TrySetResult(valid);
                return true;
            }
            public bool OnContextMenuCommand(IWebBrowser view, IBrowser browser, IFrame frame,
                IContextMenuParams parameters, CefMenuCommand command, CefEventFlags flags) => false;
            public void OnContextMenuDismissed(IWebBrowser view, IBrowser browser, IFrame frame) { }
        }
    }
}
