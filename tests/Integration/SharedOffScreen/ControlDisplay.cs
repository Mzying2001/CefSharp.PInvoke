using CefSharp;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal static partial class ControlProbe
    {
        private static async Task UntilAsync(Func<bool> condition, Func<string> diagnostic)
        {
            for (int i = 0; !condition(); i++)
            {
                if (i == 160) throw new TimeoutException(diagnostic());
                await Task.Delay(25);
            }
        }

        private sealed class Display(IWebBrowser owner, string address, string tip) : IDisplayHandler
        {
            internal volatile bool Address, Title, Progress, Console, Status, Tooltip, Cursor, Icon, Entered, Exited, Resized;
            internal int Starts, Ends, Messages, Links, Tips;
            internal volatile bool Loading, Idle, Error;
            internal void Start(object sender, FrameLoadStartEventArgs args)
            {
                if (args.Frame.IsMain && args.Url.Contains("?display=")) Starts++;
            }
            internal void End(object sender, FrameLoadEndEventArgs args)
            {
                if (args.Frame.IsMain && args.HttpStatusCode == 200) Ends++;
            }
            internal void Message(object sender, ConsoleMessageEventArgs args)
            {
                if (args.Message == "display-marker") Messages++;
            }
            internal void Link(object sender, StatusMessageEventArgs args)
            {
                if (args.Value?.EndsWith("/control-link", StringComparison.Ordinal) == true) Links++;
            }
            internal void State(object sender, LoadingStateChangedEventArgs args)
            {
                if (args.IsLoading) Loading = true;
                else if (Loading) Idle = true;
            }
            internal void Failed(object sender, LoadErrorEventArgs args)
            {
                if (!args.Frame.IsMain && args.FailedUrl.EndsWith("/request-failure", StringComparison.Ordinal)
                    && args.ErrorCode != CefErrorCode.None) Error = true;
            }
            internal void Subscribe()
            {
                owner.FrameLoadStart += Start;
                owner.FrameLoadEnd += End;
                owner.ConsoleMessage += Message;
                owner.StatusMessage += Link;
                owner.LoadingStateChanged += State;
                owner.LoadError += Failed;
            }
            internal void Detach()
            {
                owner.FrameLoadStart -= Start;
                owner.FrameLoadEnd -= End;
                owner.ConsoleMessage -= Message;
                owner.StatusMessage -= Link;
                owner.LoadingStateChanged -= State;
                owner.LoadError -= Failed;
            }
            public void OnAddressChanged(IWebBrowser view, AddressChangedEventArgs args)
            {
                if (view == owner && args.Address == address) Address = true;
            }
            public void OnTitleChanged(IWebBrowser view, TitleChangedEventArgs args)
            {
                if (view == owner && args.Title == "control-title") Title = true;
            }
            public void OnLoadingProgressChange(IWebBrowser view, IBrowser browser, double progress)
            {
                if (view == owner && progress == 1) Progress = true;
            }
            public bool OnConsoleMessage(IWebBrowser view, ConsoleMessageEventArgs args)
            {
                if (view == owner && args.Message == "display-marker") Console = true;
                return false;
            }
            public void OnStatusMessage(IWebBrowser view, StatusMessageEventArgs args)
            {
                if (view == owner && args.Value?.EndsWith("/control-link", StringComparison.Ordinal) == true) Status = true;
            }
            public bool OnTooltipChanged(IWebBrowser view, ref string text)
            {
                if (view == owner && !string.IsNullOrEmpty(text)) Tips++;
                if (view == owner && text == tip) Tooltip = true;
                return true;
            }
            public bool OnCursorChange(IWebBrowser view, IBrowser browser, IntPtr handle, CursorType type, CursorInfo info)
            {
                if (view == owner && type == CursorType.Cross) Cursor = true;
                return false;
            }
            public void OnFaviconUrlChange(IWebBrowser view, IBrowser browser, IList<string> urls)
            {
                if (view == owner && urls.Any(u => u.EndsWith("/control-icon.png", StringComparison.Ordinal))) Icon = true;
            }
            public void OnFullscreenModeChange(IWebBrowser view, IBrowser browser, bool fullscreen)
            {
                if (view != owner) return;
                if (fullscreen) Entered = true;
                else if (Entered) Exited = true;
            }
            public bool OnAutoResize(IWebBrowser view, IBrowser browser, Size size)
            {
                if (view == owner && size.Width == 371 && size.Height == 210) Resized = true;
                return true;
            }
        }

        private static async Task DisplayAsync(IWebBrowser view, string url, List<string> results)
        {
            var host = view.GetBrowser().GetHost();
            Display old = null;
            for (int i = 0; i < 2; i++)
            {
                var next = url + "?display=" + i;
                var tip = "control-tip-" + i;
                var d = new Display(view, next, tip);
                view.DisplayHandler = d;
                Require(view.DisplayHandler == d, "display assignment");
                d.Subscribe();
                try
                {
                    Require((await view.LoadUrlAsync(next).WaitAsync(Timeout)).Success, "display navigation");
                    await BrowserScenario.WaitForScriptContextAsync(view);
                    var setup = await view.EvaluateScriptAsync("""
                        document.title = 'control-title';
                        document.head.insertAdjacentHTML('beforeend','<link rel="icon" href="/control-icon.png">');
                        document.body.innerHTML = '<main style="width:371px;height:210px"><a title="control-tip" href="/control-link" style="display:block;width:90px;height:70px;cursor:crosshair">link</a><iframe hidden src="/request-failure"></iframe></main>';
                        document.querySelector('a').onclick = e => {e.preventDefault();document.documentElement.requestFullscreen()};
                        console.log('display-marker');
                        document.elementFromPoint(20,20).title
                        """.Replace("control-tip", tip));
                    Require(Equals(setup.Result, tip), "display fixture " + setup.Message);
                    await UntilAsync(() => d.Error && d.Idle, () => "failed child frame and idle");
                    host.SendMouseMoveEvent(new MouseEvent(120, 90, CefEventFlags.None), false);
                    host.SendMouseMoveEvent(new MouseEvent(20, 20, CefEventFlags.None), false);
                    if (!host.WindowRenderingDisabled)
                    {
                        // Chrome owns HWND tooltips. Confirm the hovered title and silence before
                        // independently testing the managed setter and its clearing behavior.
                        using var tools = view.GetBrowser().GetDevToolsClient();
                        for (int move = 0; move < 4; move++)
                        {
                            await tools.ExecuteDevToolsMethodAsync("Input.dispatchMouseEvent", new Dictionary<string, object>
                            {
                                ["type"] = "mouseMoved", ["x"] = 24 + move, ["y"] = 20
                            }).WaitAsync(Timeout);
                            await Task.Delay(75);
                        }
                        await Task.Delay(750);
                        var hover = await view.EvaluateScriptAsync("document.querySelector('a:hover')?.title");
                        Require(Equals(hover.Result, tip) && d.Tips == 0 && string.IsNullOrEmpty(view.TooltipText),
                            $"native hover {hover.Result} / {d.Tips} / {view.TooltipText}");
                        ((CefSharp.Internals.IWebBrowserInternal)view).SetTooltipText(tip);
                    }
                    await UntilAsync(() => d.Address && d.Title && d.Console && d.Status && (d.Tooltip || !host.WindowRenderingDisabled) && d.Cursor &&
                        d.Progress && d.Icon && d.Error && d.Loading && d.Idle && d.Links > 0 &&
                        d.Messages == 1 && d.Starts == 1 && d.Ends == 1 && view.TooltipText == tip,
                        () => $"{view.GetType()} address={d.Address} title={d.Title} console={d.Console}/{d.Messages} " +
                            $"status={d.Status}/{d.Links} tooltip={d.Tooltip}/{view.TooltipText} cursor={d.Cursor} " +
                            $"progress={d.Progress} icon={d.Icon} frames={d.Starts}/{d.Ends}");
                    await UntilAsync(() => view.Address == next && !view.IsLoading, () => $"idle {view.Address} {view.IsLoading}");
                    if (!host.WindowRenderingDisabled)
                    {
                        ((CefSharp.Internals.IWebBrowserInternal)view).SetTooltipText(string.Empty);
                        Require(view.TooltipText == string.Empty, "clear managed tooltip");
                    }
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Left, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Left, true, 1);
                    await UntilAsync(() => d.Entered, () => "enter fullscreen " + view.GetType());
                    await view.EvaluateScriptAsync("document.exitFullscreen();true");
                    await UntilAsync(() => d.Exited, () => "leave fullscreen");
                    var min = new Size(100, 100);
                    var max = new Size(500, 500);
                    host.SetAutoResizeEnabled(true, min, max);
                    try { await UntilAsync(() => d.Resized, () => "auto resize " + view.GetType()); }
                    finally { host.SetAutoResizeEnabled(false, min, max); }
                }
                finally { d.Detach(); }
                if (old != null) Require(old.Starts == 1 && old.Messages == 1 && old.Links == 0 && !old.Console, "detached events");
                old = d;
                old.Console = false;
                old.Links = 0;
            }
            view.DisplayHandler = null;
            Require(view.DisplayHandler == null, "display cleared");
            await view.EvaluateScriptAsync("console.log('display-marker');true");
            Require((await view.LoadUrlAsync(url).WaitAsync(Timeout)).Success && !old.Console && old.Messages == 1,
                "display after clear");
            foreach (string name in new[] { "FrameLoadStart", "ConsoleMessage", "StatusMessage" })
            {
                results.Add($"control.event.{name}.received");
                results.Add($"control.event.{name}.detached");
            }
            results.Add(host.WindowRenderingDisabled ? "control.tooltip" : "control.WinForms.nativeTooltip");
            results.Add("control.display");
        }
    }
}
