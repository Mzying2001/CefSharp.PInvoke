using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class Resizing : CefSharp.Handler.DisplayHandler
        {
            internal TaskCompletionSource<bool> Resized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal string LastSize { get; private set; } = "none";
            protected override bool OnAutoResize(IWebBrowser view, IBrowser browser, CefSharp.Structs.Size size)
            {
                LastSize = $"{size.Width}x{size.Height}";
                if (size.Width == 371 && size.Height == 210)
                    Resized.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                return true;
            }
        }

        private static async Task VerifyPermissionAndUnloadAsync(string url)
        {
            var resizing = new Resizing();
            var handler = new Interactions();
            using var view = new OffScreen.ChromiumWebBrowser(url + "?window-check=1", automaticallyCreateBrowser: false);
            view.DisplayHandler = resizing;
            view.JsDialogHandler = handler;
            view.PermissionHandler = handler;
            var loading = view.WaitForInitialLoadAsync();
            view.CreateBrowser();
            await Within(loading, "permission fixture");
            var host = view.GetBrowser().GetHost();
            var min = new CefSharp.Structs.Size(100, 100);
            var max = new CefSharp.Structs.Size(500, 500);
            // The fixture positions divs outside normal flow. Size a block before enabling auto-resize.
            var layout = await view.EvaluateScriptAsync(@"document.body.innerHTML = '<main style=width:371px;height:210px></main>';
                const block = document.querySelector('main');
                block.offsetWidth === 371 && block.offsetHeight === 210");
            Require(layout.Result is true, "auto-resize content layout");
            await Cef.UIThreadTaskFactory.StartNew(() => host.SetAutoResizeEnabled(true, min, max));
            if (await Task.WhenAny(resizing.Resized.Task, Task.Delay(5000)) != resizing.Resized.Task)
                throw new TimeoutException($"Expected auto-resize to 371x210, last size {resizing.LastSize}");
            Require(await resizing.Resized.Task, "auto-resize callback thread");
            await Cef.UIThreadTaskFactory.StartNew(() => host.SetAutoResizeEnabled(false, min, max));
            Require(!await Cef.UIThreadTaskFactory.StartNew(() => host.CanExecuteChromeCommand(-1)), "invalid Chrome command");
            var code = await view.EvaluateScriptAsPromiseAsync(@"return await new Promise(resolve =>
                navigator.geolocation.getCurrentPosition(() => resolve(0), e => resolve(e.code), {timeout: 3000}));",
                TimeSpan.FromSeconds(6));
            Require(handler.Prompt && Equals(code.Result, 1), "geolocation permission denied");
            await view.EvaluateScriptAsync(@"window.addEventListener('beforeunload', e => {
                e.preventDefault(); e.returnValue = 'leave';
            }); true");
            await ClickBrowserAsync(view);
            await view.EvaluateScriptAsync("setTimeout(() => location.search = '?after-unload', 0); true");
            await Within(handler.Unload.Task, "approve leaving page");
        }

        private static async Task VerifyInteractionsAsync(InputBrowser browser, string output)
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
                await VerifyDragSourceAsync(browser);
                var response = await browser.EvaluateScriptAsync("prompt('input', 'initial')");
                Require(Equals(response.Result, "accepted") && probe.Repeated, "prompt continuation and repeated completion");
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
                Task OpenMenuAsync() => Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
                });
                await OpenMenuAsync();
                await Within(probe.Dismissed.Task, "cancel custom menu");
                Require(!probe.Selected.Task.IsCompleted, "cancelled menu issued a command");
                await OpenMenuAsync();
                Require(await probe.Menu.Task.WaitAsync(TimeSpan.FromSeconds(10)), "context menu command and accelerator");
                Require(await probe.Selected.Task.WaitAsync(TimeSpan.FromSeconds(5)), "custom command");
                Require(probe.Parameters?.IsDisposed == true, "menu parameters released");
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
            internal TaskCompletionSource<bool> Dismissed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> Selected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal IContextMenuParams? Parameters;
            internal bool Prompt;
            private const CefMenuCommand Command = (CefMenuCommand)26501;

            public bool OnJSDialog(IWebBrowser view, IBrowser browser, string origin, CefJsDialogType type,
                string message, string initial, IJsDialogCallback callback, ref bool suppress)
            {
                callback.Continue(message == "input" && initial == "initial", "accepted");
                try { callback.Continue(false); }
                catch (ObjectDisposedException) { Repeated = callback.IsDisposed; }
                return true;
            }
            public bool OnBeforeUnloadDialog(IWebBrowser view, IBrowser browser, string message, bool reload,
                IJsDialogCallback callback)
            {
                Unload.TrySetResult(true);
                callback.Continue(true);
                return true;
            }
            internal TaskCompletionSource<bool> Unload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Repeated;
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
                Prompt = true;
                callback.Continue(PermissionRequestResult.Deny);
                return true;
            }

            public void OnDismissPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, PermissionRequestResult result) { }

            public void OnBeforeContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
                IContextMenuParams parameters, IMenuModel model)
            {
                model.Clear();
                Parameters = parameters;
                model.AddCheckItem(Command, "Example");
                model.SetChecked(Command, true);
                model.SetAccelerator(Command, 65, false, true, false);
                var submenu = model.AddSubMenu((CefMenuCommand)26502, "Items");
                submenu.AddRadioItem((CefMenuCommand)26503, "Radio", 1234);
                submenu.InsertSeparatorAt(0);
                submenu.SetLabelAt(1, "Radio 1");
                submenu.SetCheckedAt(1, true);
                submenu.SetEnabledAt(1, false);
                submenu.SetVisibleAt(1, false);
            }
            public bool RunContextMenu(IWebBrowser view, IBrowser browser, IFrame frame, IContextMenuParams parameters,
                IMenuModel model, IRunContextMenuCallback callback)
            {
                if (!Dismissed.Task.IsCompleted)
                {
                    callback.Cancel();
                    return true;
                }
                var submenu = model.GetSubMenuAt(1);
                bool valid = submenu.Count == 2 && submenu.GetLabelAt(1) == "Radio 1" && submenu.GetGroupIdAt(1) == 1234 &&
                    submenu.IsCheckedAt(1) && !submenu.IsVisibleAt(1) && !submenu.IsEnabledAt(1) &&
                    model.Count == 2 && model.GetCommandIdAt(0) == Command &&
                    model.IsCheckedAt(0) && model.GetLabel(Command) == "Example" &&
                    model.GetAcceleratorAt(0, out int key, out _, out bool ctrl, out _) && key == 65 && ctrl;
                Cef.UIThreadTaskFactory.StartNew(() => callback.Continue(Command, CefEventFlags.None));
                Menu.TrySetResult(valid);
                return true;
            }
            public bool OnContextMenuCommand(IWebBrowser view, IBrowser browser, IFrame frame,
                IContextMenuParams parameters, CefMenuCommand command, CefEventFlags flags)
            {
                Selected.TrySetResult(command == Command);
                return true;
            }
            public void OnContextMenuDismissed(IWebBrowser view, IBrowser browser, IFrame frame) => Dismissed.TrySetResult(true);
        }
    }
}
