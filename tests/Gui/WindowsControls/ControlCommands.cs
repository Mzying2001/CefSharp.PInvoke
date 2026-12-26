using CefSharp;
using CefSharp.Wpf;
using SharedOffScreen;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static async Task VerifyCommandsAsync(Window owner, string url, List<string> results)
        {
            using var view = new ChromiumWebBrowser(url + "?command=first");
            IWpfChromiumWebBrowser commands = view;
            var shell = new Window { Owner = owner, Content = view, Width = 320, Height = 240 };
            var initial = view.WaitForInitialLoadAsync();
            shell.Show();
            try
            {
                Require((await initial.WaitAsync(TimeSpan.FromSeconds(10))).Success, "command initial load");
                var host = view.GetBrowser().GetHost();
                void Run(ICommand command)
                {
                    Require(command.CanExecute(null), "disabled WPF command");
                    command.Execute(null);
                }
                async Task Expect(string script)
                {
                    for (int i = 0; i < 100; i++)
                    {
                        if ((await view.EvaluateScriptAsync(script)).Result is true) return;
                        await Task.Delay(25);
                    }
                    throw new TimeoutException("WPF command: " + script);
                }
                async Task Navigate(ICommand command, string page)
                {
                    // The WPF dispatcher applies history properties after CEF completes navigation.
                    for (int i = 0; !command.CanExecute(null); i++)
                    {
                        if (i == 100) throw new TimeoutException("Command unavailable for " + page);
                        await Task.Delay(25);
                    }
                    var ready = view.WaitForNavigationAsync(TimeSpan.FromSeconds(10));
                    Run(command);
                    Require((await ready).Success, "command navigation " + page);
                    await BrowserScenario.WaitForScriptContextAsync(view);
                    await Expect($"location.search === '?command={page}'");
                }

                Require((await view.LoadUrlAsync(url + "?command=next")).Success, "second history entry");
                await Navigate(commands.BackCommand, "first");
                await Navigate(commands.ForwardCommand, "next");
                await view.EvaluateScriptAsync("window.beforeReload = true");
                await Navigate(commands.ReloadCommand, "next");
                await Expect("!window.beforeReload");
                var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Stop(object? sender, LoadingStateChangedEventArgs args)
                {
                    if (args.IsLoading) view.Dispatcher.InvokeAsync(() =>
                    {
                        if (view.IsLoading && !commands.ReloadCommand.CanExecute(null))
                        {
                            Run(commands.StopCommand);
                            stopped.TrySetResult(true);
                        }
                    });
                }
                var slow = new Uri(new Uri(url), "/frame-delay?stop").AbsoluteUri;
                var aborted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Failed(object? sender, LoadErrorEventArgs args)
                {
                    if (args.Frame.IsMain && args.FailedUrl == slow)
                        aborted.TrySetResult(args.ErrorCode == CefErrorCode.Aborted);
                }
                view.LoadingStateChanged += Stop;
                view.LoadError += Failed;
                try
                {
                    view.Load(slow);
                    await Within(stopped.Task, "stop command");
                    Require(await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10)), "stop aborted navigation");
                    await Expect("location.search === '?command=next'");
                }
                finally
                {
                    view.LoadingStateChanged -= Stop;
                    view.LoadError -= Failed;
                }
                Require((await view.LoadUrlAsync(url + "?command=edit")).Success, "command editor");
                await BrowserScenario.WaitForScriptContextAsync(view);
                commands.ZoomLevel = 0.5;
                commands.ZoomLevelIncrement = 0.5;
                Require(commands.ZoomLevel == 0.5, "command zoom assignment");
                Run(commands.ZoomOutCommand);
                Require(commands.ZoomLevel == 0 && await host.GetZoomLevelAsync() == 0, "command zoom out");
                bool muted = await Cef.UIThreadTaskFactory.StartNew(() => host.IsAudioMuted);
                foreach (bool expected in new[] { !muted, muted })
                {
                    Run(commands.ToggleAudioMuteCommand);
                    for (int i = 0; await Cef.UIThreadTaskFactory.StartNew(() => host.IsAudioMuted) != expected; i++)
                    {
                        if (i == 100) throw new TimeoutException("toggle audio");
                        await Task.Delay(25);
                    }
                }

                view.Focus();
                host.SetFocus(true);
                var marker = "command" + Guid.NewGuid().ToString("N");
                await Expect($"(document.body.dataset.source='{marker}',document.body.innerHTML='<input value=abc>'," +
                    "window.editor=document.querySelector('input'),editor.focus(),editor.setSelectionRange(1,1),true)");
                Run(commands.SelectAllCommand);
                await Expect("editor.selectionStart===0 && editor.selectionEnd===3");
                using var frame = view.GetBrowser().MainFrame;
                frame.Delete();
                await Expect("editor.value===''");
                Run(commands.UndoCommand);
                await Expect("editor.value==='abc'");
                Run(commands.RedoCommand);
                await Expect("editor.value===''");
                if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" ||
                    Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_DESKTOP_EFFECTS") == "1")
                {
                    await FrameCommands.ClipboardAsync(frame, marker, () => Run(commands.CutCommand),
                        () => Run(commands.CopyCommand), () => Run(commands.PasteCommand));
                    await FrameCommands.ViewSourceAsync(frame, marker, () => Run(commands.ViewSourceCommand));
                    results.Add("wpf.externalCommands");
                }
                if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted")
                {
                    await Expect("(window.onbeforeprint=()=>window.printStarted=true,true)");
                    Run(commands.PrintCommand);
                    await Expect("window.printStarted===true");
                    results.Add("wpf.print");
                }
                Run(commands.CleanupCommand);
                Require(view.IsDisposed, "command cleanup");
                results.Add("wpf.commands");
            }
            finally { shell.Close(); }
        }
    }
}
