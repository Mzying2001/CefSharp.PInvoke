using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static async Task VerifyInteractionsAsync(IWebBrowser browser, string output)
        {
            var previous = (browser.MenuHandler, browser.JsDialogHandler, browser.DialogHandler, browser.PermissionHandler);
            var probe = new Interactions();
            browser.MenuHandler = probe;
            browser.JsDialogHandler = probe;
            browser.DialogHandler = probe;
            browser.PermissionHandler = probe;
            try
            {
                await VerifyDropAsync(browser);
                var response = await browser.EvaluateScriptAsync("prompt('input', 'initial')");
                Require(Equals(response.Result, "accepted"), "prompt continuation");
                var host = browser.GetBrowser().GetHost();
                host.RunFileDialog(CefFileDialogMode.Open, "Select", "", new[] { ".txt" }, probe);
                Require(await probe.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10)), "file dialog cancellation");
                probe.SavePath = System.IO.Path.Combine(output, "selected.txt");
                host.RunFileDialog(CefFileDialogMode.Save, "Save", probe.SavePath, new[] { ".txt" }, probe);
                Require(await probe.Saved.Task.WaitAsync(TimeSpan.FromSeconds(10)), "save callback path");
                var denied = await browser.EvaluateScriptAsPromiseAsync(@"
                    try { await navigator.mediaDevices.getUserMedia({audio:true}); return 'allowed'; }
                    catch (error) { return error.name; }", TimeSpan.FromSeconds(8));
                Require(probe.Media && Equals(denied.Result, "NotAllowedError"), $"media response {denied.Result}");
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
                (browser.MenuHandler, browser.JsDialogHandler, browser.DialogHandler, browser.PermissionHandler) = previous;
            }
        }

        private static async Task VerifyDropAsync(IWebBrowser browser)
        {
            var setup = await browser.EvaluateScriptAsync(@"(() => {
                window.dropEvents = [];
                const target = document.createElement('div');
                target.id = 'drop-target';
                target.style = 'position:fixed;inset:0;z-index:10000';
                for (const name of ['dragenter','dragover','dragleave','drop']) {
                    target.addEventListener(name, e => {
                        e.preventDefault();
                        dropEvents.push(name == 'drop' ? e.dataTransfer.getData('text/plain') : name);
                    });
                }
                document.body.append(target);
                return true;
            })()");
            Require(setup.Result is true, "install drop target");
            try
            {
                using var payload = DragData.Create();
                payload.FragmentText = "transfer";
                var host = browser.GetBrowser().GetHost();
                var point = new MouseEvent(30, 30, CefEventFlags.None);
                const CefSharp.Enums.DragOperationsMask copy = CefSharp.Enums.DragOperationsMask.Copy;
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    host.DragTargetDragEnter(payload, point, copy);
                    host.DragTargetDragOver(point, copy);
                    host.DragTargetDragLeave();
                    host.DragTargetDragEnter(payload, point, copy);
                    host.DragTargetDragOver(point, copy);
                });
                await browser.EvaluateScriptAsPromiseAsync(@"
                    for (let i = 0; i < 100 && dropEvents.length < 5; i++) await new Promise(r => setTimeout(r, 20));
                    return dropEvents.length;");
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    host.DragTargetDragDrop(point);
                });
                var observed = await browser.EvaluateScriptAsPromiseAsync(@"
                    for (let i = 0; i < 100 && !dropEvents.includes('transfer'); i++) await new Promise(r => setTimeout(r, 20));
                    return dropEvents.join(',');");
                Require(Equals(observed.Result, "dragenter,dragover,dragleave,dragenter,dragover,transfer"),
                    $"drop events {observed.Result}");
            }
            finally { await browser.EvaluateScriptAsync("document.getElementById('drop-target').remove()"); }
        }

        private sealed class AudioProbe : IAudioHandler
        {
            internal TaskCompletionSource<bool> Samples { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int requestedRate;
            private int channels;

            public bool GetAudioParameters(IWebBrowser view, IBrowser browser, ref CefSharp.Structs.AudioParameters parameters)
            {
                requestedRate = parameters.SampleRate;
                return true;
            }

            public void OnAudioStreamStarted(IWebBrowser view, IBrowser browser, CefSharp.Structs.AudioParameters parameters, int count)
            {
                if (requestedRate <= 0 || parameters.SampleRate != requestedRate || parameters.FramesPerBuffer <= 0 || count <= 0)
                    Samples.TrySetResult(false);
                channels = count;
            }

            public void OnAudioStreamPacket(IWebBrowser view, IBrowser browser, IntPtr data, int frames, long pts)
            {
                if (Samples.Task.IsCompleted) { return; }
                if (channels <= 0 || frames <= 0 || data == IntPtr.Zero) { Samples.TrySetResult(false); return; }
                var values = new float[frames];
                System.Runtime.InteropServices.Marshal.Copy(System.Runtime.InteropServices.Marshal.ReadIntPtr(data), values, 0, frames);
                if (Array.Exists(values, x => !float.IsFinite(x) || Math.Abs(x) > 1)) { Samples.TrySetResult(false); }
                else if (Array.Exists(values, x => Math.Abs(x) > 0.001f)) { Samples.TrySetResult(true); }
            }

            public void OnAudioStreamStopped(IWebBrowser view, IBrowser browser) => Stopped.TrySetResult(true);
            public void OnAudioStreamError(IWebBrowser view, IBrowser browser, string message) =>
                Samples.TrySetException(new InvalidOperationException(message));
            public void Dispose() { }
        }

        private static async Task VerifyAudioAsync(IWebBrowser browser, AudioProbe audio)
        {
            var start = await browser.EvaluateScriptAsync(@"(() => {
                window.probeAudio = new AudioContext();
                const tone = probeAudio.createOscillator();
                const gain = probeAudio.createGain();
                gain.gain.value = 0.1;
                tone.connect(gain).connect(probeAudio.destination);
                tone.start();
                probeAudio.resume();
                return true;
            })()");
            Require(start.Result is true, "start audio fixture");
            try { Require(await audio.Samples.Task.WaitAsync(TimeSpan.FromSeconds(8)), "audio parameters and samples"); }
            finally { await browser.EvaluateScriptAsync("probeAudio.close(); true"); }
            await Within(audio.Stopped.Task, "audio stop");
        }

        private sealed class Interactions : IJsDialogHandler, IDialogHandler, IRunFileDialogCallback, IContextMenuHandler, IPermissionHandler
        {
            internal string? SavePath { get; set; }
            internal bool Media { get; private set; }
            internal TaskCompletionSource<bool> Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
                if (mode == CefFileDialogMode.Save && SavePath != null)
                    Cef.UIThreadTaskFactory.StartNew(() => callback.Continue(new List<string> { SavePath }));
                else
                    Cef.UIThreadTaskFactory.StartNew(callback.Cancel);
                return true;
            }
            public void OnFileDialogDismissed(IList<string> paths)
            {
                if (SavePath == null) { Cancelled.TrySetResult(paths == null || paths.Count == 0); }
                else { Saved.TrySetResult(paths?.Count == 1 && paths[0] == SavePath); }
            }

            public bool OnRequestMediaAccessPermission(IWebBrowser view, IBrowser browser, IFrame frame,
                string origin, MediaAccessPermissionType permissions, IMediaAccessCallback callback)
            {
                Media = permissions != 0 && origin.StartsWith("http://127.0.0.1:", StringComparison.Ordinal);
                callback.Cancel();
                return true;
            }

            public bool OnShowPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, string origin,
                PermissionRequestType permissions, IPermissionPromptCallback callback)
            {
                callback.Continue(PermissionRequestResult.Deny);
                return true;
            }

            public void OnDismissPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, PermissionRequestResult result) { }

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
