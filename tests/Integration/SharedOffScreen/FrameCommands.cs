using CefSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static class FrameCommands
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        internal static async Task VerifyAsync(IWebBrowser view, string url, List<string> results)
        {
            var browser = view.GetBrowser();
            var endpoint = new Uri(new Uri(url), "/frame-post").AbsoluteUri;
            using (var original = browser.MainFrame)
            {
                await PostAsync(view, original, endpoint, "parent");
            }
            await BrowserScenario.WaitForScriptContextAsync(view);
            using var main = browser.MainFrame;
            await ExpectAsync(main, "document.body.innerText.trim() === 'parent'");
            var loaded = await main.EvaluateScriptAsPromiseAsync("""
                const child = document.createElement('iframe');
                child.name = 'command-target';
                child.src = '/frame-delay?commands';
                return await new Promise(resolve => {
                    child.onload = () => resolve(true);
                    document.body.append(child);
                });
                """, Timeout);
            if (loaded.Result is not true) throw new InvalidOperationException("Command iframe " + loaded.Message);
            using (var target = browser.GetFrameByName("command-target"))
            {
                if (target == null || target.IsMain) throw new InvalidOperationException("Missing command target");
                await PostAsync(view, target, endpoint, "child");
            }
            // Navigation can replace the RenderFrameHost even for a same-origin POST.
            using var child = browser.GetFrameByName("command-target");
            await ExpectAsync(child, "document.body.innerText.trim() === 'child'");
            await ExpectAsync(main, "document.body.innerText.trim() === 'parent'");
            results.Add("frame.post");

            // External viewers and system clipboard writes belong on disposable desktops.
            bool external = Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" ||
                Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_DESKTOP_EFFECTS") == "1";
            foreach (var frame in new[] { child, main })
            {
                string name = frame.IsMain ? "parent" : "child";
                var other = frame.IsMain ? child : main;
                var marker = name + Guid.NewGuid().ToString("N");
                await ExpectAsync(frame, $$"""
                    (() => {
                        document.body.dataset.source = '{{marker}}';
                        const input = document.createElement('input');
                        input.value = '{{name}}';
                        document.body.append(input);
                        input.focus();
                        input.setSelectionRange(1,1);
                        return document.activeElement === input;
                    })()
                    """);
                for (int i = 0; i < 100 && (!frame.IsFocused || other.IsFocused); i++) await Task.Delay(20);
                using var focused = browser.FocusedFrame;
                if (!frame.IsFocused || other.IsFocused || focused?.Identifier != frame.Identifier)
                    throw new InvalidOperationException("Wrong focused frame " + name);
                frame.SelectAll();
                await ExpectAsync(frame, "document.activeElement.selectionStart === 0 && document.activeElement.selectionEnd === " + name.Length);
                frame.Delete();
                await ExpectAsync(frame, "document.activeElement.value === ''");
                frame.Undo();
                await ExpectAsync(frame, $"document.activeElement.value === '{name}'");
                frame.Redo();
                await ExpectAsync(frame, "document.activeElement.value === ''");
                if (external)
                {
                    await ClipboardAsync(frame, marker);
                    await ViewSourceAsync(frame, marker);
                }
                await ExpectAsync(other, frame.IsMain ? "document.querySelector('input').value === ''" :
                    "document.querySelector('input') === null");
            }
            results.Add("frame.focus");
            results.Add("frame.history");
            if (external) results.AddRange(new[] { "frame.clipboard", "frame.source" });
        }

        private static async Task PostAsync(IWebBrowser view, IFrame target, string endpoint, string body)
        {
            using var request = target.CreateRequest(true);
            request.Url = endpoint;
            request.Method = "POST";
            request.PostData.AddData(body, Encoding.UTF8);
            bool main = target.IsMain;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void End(object sender, FrameLoadEndEventArgs args)
            {
                if (args.Url == endpoint)
                    done.TrySetResult(args.HttpStatusCode == 200 && args.Frame.IsMain == main &&
                        (main || args.Frame.Name == "command-target"));
            }
            view.FrameLoadEnd += End;
            try
            {
                target.LoadRequest(request);
                if (!await done.Task.WaitAsync(Timeout)) throw new InvalidOperationException("Wrong POST frame " + body);
            }
            finally { view.FrameLoadEnd -= End; }
        }

        public static async Task ClipboardAsync(IFrame frame, string marker, Action cut = null, Action copy = null, Action paste = null)
        {
            foreach (var operation in new[] { "copy", "cut" })
            {
                string value = marker + operation;
                await ExpectAsync(frame, $"(document.activeElement.value = '{value}', document.activeElement.select(), true)");
                if (operation == "cut")
                {
                    (cut ?? frame.Cut)();
                    await ExpectAsync(frame, "document.activeElement.value === ''");
                }
                else
                {
                    (copy ?? frame.Copy)();
                    await ExpectAsync(frame, $"document.activeElement.value === '{value}'");
                    frame.Delete();
                    await ExpectAsync(frame, "document.activeElement.value === ''");
                }
                (paste ?? frame.Paste)();
                await ExpectAsync(frame, $"document.activeElement.value === '{value}'");
            }
            await ExpectAsync(frame, "(document.activeElement.value = '', true)");
        }

        public static async Task ViewSourceAsync(IFrame frame, string marker, Action show = null)
        {
            string source = await frame.GetSourceAsync().WaitAsync(Timeout);
            if (!source.Contains(marker)) throw new InvalidOperationException("Missing source marker");
            if (OperatingSystem.IsMacOS())
            {
                (show ?? frame.ViewSource)();
                for (int i = 0; i < 100; i++)
                {
                    if (await Cef.UIThreadTaskFactory.StartNew(() => MacSourceWindow.CheckAndClose(source))) return;
                    await Task.Delay(30);
                }
                throw new InvalidOperationException("Missing AppKit source window " + marker);
            }
            string path = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
            string pattern = OperatingSystem.IsWindows() ? "*.txt" : "CEFSource*.txt";
            var existing = new HashSet<string>(Directory.GetFiles(path, pattern));
            (show ?? frame.ViewSource)();
            for (int i = 0; i < 100; i++)
            {
                await Task.Delay(30);
                foreach (string file in Directory.EnumerateFiles(path, pattern))
                {
                    if (existing.Contains(file)) continue;
                    try
                    {
                        if (new FileInfo(file).Length == Encoding.UTF8.GetByteCount(source) &&
                            File.ReadAllText(file) == source)
                        {
                            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted")
                                await CloseSourceWindowAsync(file);
                            return;
                        }
                    }
                    catch (IOException) { }
                }
            }
            throw new InvalidOperationException("Missing external frame source " + marker);
        }

        private static async Task CloseSourceWindowAsync(string file)
        {
            // Hosted Windows runners open a new Notepad window for each CEF export.
            string name = Path.GetFileNameWithoutExtension(file);
            // Notepad can hide the temporary extension and take several seconds on first launch.
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) name = Path.GetFileNameWithoutExtension(name);
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(15))
            {
                var editors = Process.GetProcessesByName("notepad");
                try
                {
                    foreach (var editor in editors)
                    {
                        if (!editor.MainWindowTitle.Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!editor.CloseMainWindow()) throw new InvalidOperationException("Cannot close viewer " + name);
                        await editor.WaitForExitAsync().WaitAsync(Timeout);
                        return;
                    }
                }
                finally { foreach (var editor in editors) editor.Dispose(); }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Missing source window " + name);
        }

        private static async Task ExpectAsync(IFrame frame, string expression)
        {
            for (int i = 0; i < 80; i++)
            {
                if ((await frame.EvaluateScriptAsync(expression, timeout: Timeout)).Result is true) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("Frame command failed " + frame.Url + " " + expression);
        }
    }
}
