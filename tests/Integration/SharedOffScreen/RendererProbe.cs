using CefSharp;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class RendererProbe : IRenderProcessMessageHandler
    {
        private readonly TaskCompletionSource<string> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> focused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnContextCreated(IWebBrowser control, IBrowser browser, IFrame frame)
        {
            if (frame.Name == "context-probe" && Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
                created.TrySetResult(frame.Identifier);
        }

        public void OnContextReleased(IWebBrowser control, IBrowser browser, IFrame frame)
        {
            if (created.Task.IsCompletedSuccessfully && created.Task.Result == frame.Identifier &&
                Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { released.TrySetResult(frame.Identifier); }
        }

        public void OnFocusedNodeChanged(IWebBrowser control, IBrowser browser, IFrame frame, IDomNode node)
        {
            if (node?["id"] == "context-input")
                focused.TrySetResult(frame.IsMain && node.TagName == "INPUT" && node.HasAttribute("id") &&
                    node.AttributeNames.Contains("id") && !node.HasAttribute("missing") && Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
        }

        public void OnUncaughtException(IWebBrowser control, IBrowser browser, IFrame frame, JavascriptException exception)
        {
            if (exception.Message == "Uncaught Error: child-uncaught")
                failed.TrySetResult(created.Task.IsCompletedSuccessfully && frame.Identifier == created.Task.Result && Cef.CurrentlyOnThread(CefThreadIds.TID_UI) &&
                    exception.StackTrace is [{ FunctionName: "childThrow", LineNumber: 1, ColumnNumber: > 0 }, ..]
                    ? "ok" : System.Text.Json.JsonSerializer.Serialize(exception));
        }

        public static async Task VerifyAsync(IWebBrowser control, List<string> results)
        {
            await BrowserScenario.WaitForScriptContextAsync(control);
            var previous = control.RenderProcessMessageHandler;
            var probe = new RendererProbe();
            control.RenderProcessMessageHandler = probe;
            var timeout = TimeSpan.FromSeconds(6);
            try
            {
                if (!ReferenceEquals(control.RenderProcessMessageHandler, probe))
                    throw new InvalidOperationException("Renderer handler assignment");
                var setup = await control.EvaluateScriptAsync("""
                    (() => {
                        const input = document.createElement('input');
                        input.id = 'context-input';
                        document.body.append(input);
                        input.focus();
                        const child = document.createElement('iframe');
                        child.name = 'context-probe';
                        child.srcdoc = "<script>setTimeout(function childThrow(){throw new Error('child-uncaught')},0)</script>";
                        document.body.append(child);
                        return true;
                    })()
                    """, timeout);
                if (!setup.Success || !await probe.focused.Task.WaitAsync(timeout))
                    throw new InvalidOperationException("Renderer focus mismatch " + setup.Message);
                var error = await probe.failed.Task.WaitAsync(timeout);
                if (error != "ok") { throw new InvalidOperationException("Child exception mismatch " + error); }
                await control.EvaluateScriptAsync("document.querySelector('iframe[name=context-probe]').srcdoc = 'next'", timeout);
                if (await probe.released.Task.WaitAsync(timeout) != await probe.created.Task.WaitAsync(timeout))
                    throw new InvalidOperationException("Released a different frame");
                results.Add("renderer.context");
                results.Add("renderer.node");
            }
            finally
            {
                control.RenderProcessMessageHandler = previous;
                if (!ReferenceEquals(control.RenderProcessMessageHandler, previous))
                    throw new InvalidOperationException("Renderer handler restore");
                await control.EvaluateScriptAsync("document.querySelector('iframe[name=context-probe]')?.remove(); document.getElementById('context-input')?.remove()", timeout);
            }
        }
    }
}
