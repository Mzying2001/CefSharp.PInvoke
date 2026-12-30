using CefSharp;
using CefSharp.Callback;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal static partial class ControlProbe
    {
        private sealed class Handlers(IWebBrowser owner) : CefSharp.Handler.RequestHandler,
            IFindHandler, IFrameHandler, ILifeSpanHandler, IDownloadHandler, IJsDialogHandler, IDialogHandler,
            IRunFileDialogCallback, IPermissionHandler, IDragHandler, IAudioHandler, IFocusHandler, IKeyboardHandler
        {
            private readonly ConcurrentDictionary<string, int> calls = new();
            private void Seen(IWebBrowser view, string name)
            {
                calls.AddOrUpdate(view == owner ? name : "foreign", 1, (_, count) => count + 1);
            }
            internal string Summary => string.Join(",", calls.OrderBy(c => c.Key).Select(c => c.Key + "=" + c.Value));
            internal bool Has(string name) => calls.ContainsKey(name);
            internal void Assign(Handlers value)
            {
                owner.RequestHandler = value;
                owner.FindHandler = value;
                owner.FrameHandler = value;
                owner.LifeSpanHandler = value;
                owner.DownloadHandler = value;
                owner.JsDialogHandler = value;
                owner.DialogHandler = value;
                owner.PermissionHandler = value;
                owner.DragHandler = value;
                owner.AudioHandler = value;
                owner.FocusHandler = value;
                owner.KeyboardHandler = value;
                Require(owner.RequestHandler == value && owner.FindHandler == value && owner.FrameHandler == value &&
                    owner.LifeSpanHandler == value && owner.DownloadHandler == value && owner.JsDialogHandler == value &&
                    owner.DialogHandler == value && owner.PermissionHandler == value && owner.DragHandler == value &&
                    owner.AudioHandler == value && owner.FocusHandler == value && owner.KeyboardHandler == value, "handler identity");
            }

            protected override bool OnBeforeBrowse(IWebBrowser view, IBrowser browser, IFrame frame, IRequest request,
                bool gesture, bool redirect)
            {
                if (frame.IsMain && request.Url.Contains("?handlers=")) Seen(view, "request");
                return false;
            }
            public void OnFindResult(IWebBrowser view, IBrowser browser, int id, int count, Rect rect, int ordinal, bool final)
            {
                if (final && count == 2) Seen(view, "find");
            }
            public void OnFrameCreated(IWebBrowser view, IBrowser browser, IFrame frame)
            {
                if (!frame.IsMain) Seen(view, "frame");
            }
            public void OnFrameAttached(IWebBrowser view, IBrowser browser, IFrame frame, bool reattached) { }
            public void OnFrameDetached(IWebBrowser view, IBrowser browser, IFrame frame) { }
            public void OnMainFrameChanged(IWebBrowser view, IBrowser browser, IFrame before, IFrame after) { }
            public bool OnBeforePopup(IWebBrowser view, IBrowser browser, IFrame frame, string url, string name,
                WindowOpenDisposition disposition, bool gesture, IPopupFeatures features, IWindowInfo window,
                IBrowserSettings settings, ref bool noAccess, out IWebBrowser newBrowser)
            {
                newBrowser = null;
                if (url.EndsWith("/handler-popup", StringComparison.Ordinal)) Seen(view, "life");
                return true;
            }
            public void OnAfterCreated(IWebBrowser view, IBrowser browser) { }
            public bool DoClose(IWebBrowser view, IBrowser browser) => false;
            public void OnBeforeClose(IWebBrowser view, IBrowser browser) { }
            public bool CanDownload(IWebBrowser view, IBrowser browser, string url, string method)
            {
                if (url.Contains("/download?handler")) Seen(view, "download");
                return false;
            }
            public bool OnBeforeDownload(IWebBrowser view, IBrowser browser, DownloadItem item, IBeforeDownloadCallback callback)
            {
                callback.Dispose();
                return true;
            }
            public void OnDownloadUpdated(IWebBrowser view, IBrowser browser, DownloadItem item, IDownloadItemCallback callback)
            {
                if (item.IsInProgress) callback.Cancel();
                callback.Dispose();
            }
            public bool OnJSDialog(IWebBrowser view, IBrowser browser, string origin, CefJsDialogType type,
                string message, string initial, IJsDialogCallback callback, ref bool suppress)
            {
                if (message == "handler") Seen(view, "prompt");
                callback.Continue(true, "answer");
                return true;
            }
            public bool OnBeforeUnloadDialog(IWebBrowser view, IBrowser browser, string message, bool reload, IJsDialogCallback callback) => false;
            public void OnResetDialogState(IWebBrowser view, IBrowser browser) { }
            public void OnDialogClosed(IWebBrowser view, IBrowser browser) { }
            public bool OnFileDialog(IWebBrowser view, IBrowser browser, CefFileDialogMode mode, string title,
                string path, IReadOnlyCollection<string> filters, IReadOnlyCollection<string> extensions,
                IReadOnlyCollection<string> descriptions, IFileDialogCallback callback)
            {
                if (mode == CefFileDialogMode.Open) Seen(view, "dialog");
                Cef.UIThreadTaskFactory.StartNew(callback.Cancel);
                return true;
            }
            public void OnFileDialogDismissed(IList<string> paths)
            {
                if (paths == null || paths.Count == 0) Seen(owner, "dismissed");
            }
            public bool OnRequestMediaAccessPermission(IWebBrowser view, IBrowser browser, IFrame frame,
                string origin, MediaAccessPermissionType permissions, IMediaAccessCallback callback)
            {
                if (permissions != 0 && origin.StartsWith("http://", StringComparison.Ordinal)) Seen(view, "permission");
                callback.Cancel();
                return true;
            }
            public bool OnShowPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, string origin,
                PermissionRequestType permissions, IPermissionPromptCallback callback)
            {
                Seen(view, "permission");
                callback.Continue(PermissionRequestResult.Deny);
                return true;
            }
            public void OnDismissPermissionPrompt(IWebBrowser view, IBrowser browser, ulong id, PermissionRequestResult result) { }
            public bool OnDragEnter(IWebBrowser view, IBrowser browser, IDragData data, DragOperationsMask mask)
            {
                if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && browser.Identifier == owner.GetBrowser().Identifier &&
                    data.FragmentText == "probe" && mask == DragOperationsMask.Copy) Seen(view, "drag");
                return true;
            }
            public void OnDraggableRegionsChanged(IWebBrowser view, IBrowser browser, IFrame frame, IList<DraggableRegion> regions)
            {
                if (frame.IsMain && Cef.CurrentlyOnThread(CefThreadIds.TID_UI) &&
                    regions?.Any(r => r.Draggable && r.Width > 0 && r.Height > 0) == true) Seen(view, "region");
            }
            private int rate;
            private int channels;
            public bool GetAudioParameters(IWebBrowser view, IBrowser browser, ref AudioParameters options)
            {
                rate = options.SampleRate;
                if (rate > 0) Seen(view, "audio");
                return true;
            }
            public void OnAudioStreamStarted(IWebBrowser view, IBrowser browser, AudioParameters options, int count)
            {
                channels = count;
                Seen(view, count > 0 && rate > 0 && options.SampleRate == rate && options.FramesPerBuffer > 0
                    ? "started" : "error");
            }
            public void OnAudioStreamPacket(IWebBrowser view, IBrowser browser, IntPtr data, int frames, long pts)
            {
                if (Has("samples")) { return; }
                if (!Has("started") || channels <= 0 || frames <= 0 || data == IntPtr.Zero)
                {
                    Seen(view, "error");
                    return;
                }
                var samples = new float[frames];
                var first = System.Runtime.InteropServices.Marshal.ReadIntPtr(data);
                if (first == IntPtr.Zero) { Seen(view, "error"); return; }
                System.Runtime.InteropServices.Marshal.Copy(first, samples, 0, frames);
                if (Array.Exists(samples, value => !float.IsFinite(value) || Math.Abs(value) > 1))
                    Seen(view, "error");
                else if (Array.Exists(samples, value => Math.Abs(value) > 0.001f))
                    Seen(view, "samples");
            }
            public void OnAudioStreamStopped(IWebBrowser view, IBrowser browser) => Seen(view, "stopped");
            internal volatile int DisconnectBrowser;
            public void OnAudioStreamError(IWebBrowser view, IBrowser browser, string message)
            {
                var expected = DisconnectBrowser;
                Seen(view, expected > 0 && browser.Identifier == expected && Has("samples") &&
                    !string.IsNullOrWhiteSpace(message) ? "disconnected" : "error");
            }
            public void Dispose() { }
            public void OnGotFocus(IWebBrowser view, IBrowser browser) => Seen(view, "got");
            public bool OnSetFocus(IWebBrowser view, IBrowser browser, CefFocusSource source)
            {
                Seen(view, "focus");
                return false;
            }
            public void OnTakeFocus(IWebBrowser view, IBrowser browser, bool next) => Seen(view, "take");
            public bool OnPreKeyEvent(IWebBrowser view, IBrowser browser, KeyType type, int code, int native,
                CefEventFlags modifiers, bool system, ref bool shortcut)
            {
                if (code == 0x77) Seen(view, "pre");
                return false;
            }
            public bool OnKeyEvent(IWebBrowser view, IBrowser browser, KeyType type, int code, int native,
                CefEventFlags modifiers, bool system)
            {
                if (code == 0x77 && Has("pre")) Seen(view, "key");
                return false;
            }
        }

        private static async Task HandlersAsync(IWebBrowser view, string url, List<string> results)
        {
            var host = view.GetBrowser().GetHost();
            Handlers previous = null;
            for (int i = 0; i < 2; i++)
            {
                // Denial is cached per origin. Use a fresh loopback origin for the replacement.
                var h = new Handlers(view);
                h.Assign(h);
                // Callbacks before the last property is replaced still belong to the previous handler.
                string snapshot = previous?.Summary;
                Require((await view.LoadUrlAsync((i == 0 ? url : url.Replace("127.0.0.1", "localhost")) + "?handlers=" + i).WaitAsync(Timeout)).Success, "handler navigation");
                await BrowserScenario.WaitForScriptContextAsync(view);
                var prompt = await view.EvaluateScriptAsync("""
                    document.body.innerHTML = '<button style="width:80px;height:40px" onclick="window.open(\'/handler-popup\')">probe</button><a style="display:block;width:80px;height:40px" download href="/download?handler">download</a><main style="-webkit-app-region:drag">matchMe matchMe</main>';
                    prompt('handler')
                    """);
                Require(prompt.Result is "answer", "handler prompt " + prompt.Message);
                host.SetFocus(false);
                host.SetFocus(true);
                // Drive the two handler triggers with user activation independently of compositor hit testing.
                using (var tools = view.GetBrowser().GetDevToolsClient())
                {
                    async Task ClickAsync(string selector, string callback)
                    {
                        var response = await tools.Runtime.EvaluateAsync(
                            $"document.querySelector('{selector}').click()", userGesture: true).WaitAsync(Timeout);
                        Require(response.ExceptionDetails == null, "handler click " + selector);
                        await UntilAsync(() => h.Has(callback), () => $"{view.GetType()} {i} {callback}: {h.Summary}");
                    }
                    await ClickAsync("button", "life");
                    await ClickAsync("a", "download");
                }
                host.Find("matchMe", true, true, false);
                await UntilAsync(() => h.Has("find"), () => "find " + h.Summary);
                host.StopFinding(true);
                host.RunFileDialog(CefFileDialogMode.Open, "handler", "", new[] { ".txt" }, h);
                await UntilAsync(() => h.Has("dismissed"), () => "dialog " + h.Summary);
                if (host.WindowRenderingDisabled)
                {
                    using var data = DragData.Create();
                    data.FragmentText = "probe";
                    await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        host.DragTargetDragEnter(data, new MouseEvent(20, 20, CefEventFlags.None), DragOperationsMask.Copy);
                        host.DragTargetDragLeave();
                    });
                    await UntilAsync(() => h.Has("drag"), () => $"Drag enter {i}: {h.Summary}");
                }
                void Key(int code)
                {
                    foreach (var type in new[] { KeyEventType.RawKeyDown, KeyEventType.KeyUp })
                        host.SendKeyEvent(new KeyEvent
                        {
                            WindowsKeyCode = code, Type = type,
                            NativeKeyCode = OperatingSystem.IsMacOS() ? (code == 9 ? 48 : 100) : 0
                        });
                }
                Key(0x77);
                await view.EvaluateScriptAsync("document.querySelector('a').focus()");
                Key(9);
                var permission = await view.EvaluateScriptAsPromiseAsync("""
                    window.sound = new AudioContext();
                    const tone = sound.createOscillator();
                    const gain = sound.createGain(); gain.gain.value = 0.05;
                    tone.connect(gain).connect(sound.destination); tone.start(); sound.resume();
                    try { await navigator.mediaDevices.getUserMedia({audio:true}); return "allowed"; }
                    catch (error) { return error.name; }
                    """, Timeout);
                Require(permission.Result is "NotAllowedError", "permission denial " + permission.Result);
                await UntilAsync(() => h.Has("samples"), () => "audio " + h.Summary);
                if (i == 0 && AudioDisconnect.Enabled)
                {
                    h.DisconnectBrowser = view.GetBrowser().Identifier;
                    if (await AudioDisconnect.DisconnectAsync())
                    {
                        await UntilAsync(() => h.Has("disconnected"), () => "audio disconnect " + h.Summary);
                        results.Add("audio.disconnected");
                    }
                    h.DisconnectBrowser = 0;
                }
                await view.EvaluateScriptAsPromiseAsync("await sound.close();return true;", Timeout);
                var expected = "request find frame life download prompt dialog dismissed permission region audio started samples stopped focus got take pre key".Split(' ');
                await UntilAsync(() => expected.All(h.Has), () => $"{view.GetType()} {i}: {h.Summary}");
                Require(!h.Has("foreign") && !h.Has("error") && previous?.Summary == snapshot,
                    $"{view.GetType()} {i} replaced handler: {snapshot} -> {previous?.Summary}, current: {h.Summary}");
                previous = h;
            }
            previous.Assign(null);
            string cleared = previous.Summary;
            Require((await view.LoadUrlAsync(url + "?handlers=clear").WaitAsync(Timeout)).Success &&
                previous.Summary == cleared, "cleared handler");
            results.Add("control.handlerReplacement");
            if (host.WindowRenderingDisabled) results.Add("drag.enter");
            results.Add("drag.regions");
            results.Add("audio.stream");
        }
    }
}
