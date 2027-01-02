using CefSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class SpellingProbe(IWebBrowser owner) : IContextMenuHandler
    {
        private readonly TaskCompletionSource<(string Word, bool Enabled)> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            bool enabled = parameters.IsSpellCheckEnabled;
            if (word == "spelingg") browser.GetHost().ReplaceMisspelling("corrected");
            observed.TrySetResult((word, enabled));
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
                using var context = host.RequestContext;
                var languages = await Cef.UIThreadTaskFactory.StartNew(() => context.GetPreference("intl.accept_languages"));
                await tools.Input.InsertTextAsync("spelingg ").WaitAsync(timeout);
                const string read = "document.getElementById('spell-probe').value";
                var elapsed = Stopwatch.StartNew();
                bool refreshed = false;
                for (int attempt = 1; elapsed.Elapsed < timeout; attempt++)
                {
                    // Give pending spell checks time to finish before requesting a fresh edit.
                    if (!refreshed && elapsed.Elapsed >= TimeSpan.FromSeconds(2))
                    {
                        host.SetFocus(true);
                        await view.EvaluateScriptAsync("document.getElementById('spell-probe').select()");
                        await tools.Input.InsertTextAsync("spelingg ").WaitAsync(timeout);
                        refreshed = true;
                    }
                    await Task.Delay(500);
                    var state = await view.EvaluateScriptAsync("""
                        (() => {
                            const input = document.getElementById('spell-probe');
                            if (input.value !== 'spelingg ' || !input.spellcheck) return 'invalid';
                            return document.activeElement === input && document.hasFocus() ? 'focused' : 'blurred';
                        })()
                        """);
                    if (state.Result is not ("focused" or "blurred"))
                        throw new InvalidOperationException("Spelling input or spellcheck attribute changed");
                    if (state.Result is "blurred")
                    {
                        host.SetFocus(true);
                        await view.EvaluateScriptAsync("document.getElementById('spell-probe').focus()");
                    }
                    var probe = new SpellingProbe(view);
                    view.MenuHandler = probe;
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
                    var (word, enabled) = await probe.observed.Task.WaitAsync(timeout);
                    Trace.WriteLine($"Spelling {view.GetType().FullName} attempt={attempt} elapsedMs={elapsed.ElapsedMilliseconds} " +
                        $"focusBeforeClick={state.Result} languages={languages} enabled={enabled} word={word}");
                    if (string.IsNullOrEmpty(word)) continue;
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
