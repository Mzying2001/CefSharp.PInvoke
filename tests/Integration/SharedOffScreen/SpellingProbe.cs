using CefSharp;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class SpellingProbe(IWebBrowser owner) : IContextMenuHandler
    {
        private readonly TaskCompletionSource<string> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnBeforeContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model)
        {
            model.Clear();
            var word = parameters.MisspelledWord;
            if (view != owner || browser.Identifier != owner.GetBrowser().Identifier || !parameters.IsEditable ||
                !Cef.CurrentlyOnThread(CefThreadIds.TID_UI) || !string.IsNullOrEmpty(word) && word != "spelingg")
            {
                observed.TrySetException(new InvalidOperationException("Unexpected spell check target " + word));
                return;
            }
            if (word == "spelingg") browser.GetHost().ReplaceMisspelling("corrected");
            observed.TrySetResult(word);
        }

        public bool RunContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback) => false;
        public bool OnContextMenuCommand(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, CefMenuCommand command, CefEventFlags flags) => false;
        public void OnContextMenuDismissed(IWebBrowser view, IBrowser browser, IFrame frame) { }

        internal static async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            var original = view.MenuHandler;
            var host = view.GetBrowser().GetHost();
            var timeout = TimeSpan.FromSeconds(8);
            try
            {
                host.SetFocus(true);
                var setup = await view.EvaluateScriptAsync("""
                    var field = document.createElement('input');
                    field.id='spell-probe'; field.lang='en-US'; field.spellcheck=true;
                    field.style='position:fixed;left:0;top:0;z-index:2147483647;width:140px;height:40px;font:16px sans-serif';
                    document.body.appendChild(field); field.focus();
                    document.elementFromPoint(20,20) === field
                    """);
                if (setup.Result is not true) throw new InvalidOperationException("Spelling input hit test");
                using var tools = view.GetBrowser().GetDevToolsClient();
                await tools.Input.InsertTextAsync("spelingg ").WaitAsync(timeout);
                const string read = "document.getElementById('spell-probe').value";
                if ((await view.EvaluateScriptAsync(read)).Result is not "spelingg ")
                    throw new InvalidOperationException("Spelling input");
                foreach (int delay in new[] { 500, 1500, 2000 })
                {
                    if (delay > 500)
                    {
                        await view.EvaluateScriptAsync("document.getElementById('spell-probe').select()");
                        await tools.Input.InsertTextAsync("spelingg ").WaitAsync(timeout);
                    }
                    await Task.Delay(delay);
                    var probe = new SpellingProbe(view);
                    view.MenuHandler = probe;
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
                    if (string.IsNullOrEmpty(await probe.observed.Task.WaitAsync(timeout))) continue;
                    for (int i = 0; i < 100; i++)
                    {
                        if ((await view.EvaluateScriptAsync(read)).Result is "corrected ")
                        {
                            results.Add("host.dictionary.corrected");
                            return;
                        }
                        await Task.Delay(25);
                    }
                    throw new InvalidOperationException("Marked misspelling was not replaced");
                }
                results.Add("host.dictionary.unmarked");
            }
            finally
            {
                view.MenuHandler = original;
                await view.EvaluateScriptAsync("document.getElementById('spell-probe')?.remove()");
            }
        }
    }
}
