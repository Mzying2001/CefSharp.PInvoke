using CefSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class FrameLifecycle(IWebBrowser owner) : IFrameHandler
    {
        private readonly int browserId = owner.GetBrowser().Identifier;
        private readonly ConcurrentQueue<(string Action, string Id, string Next)> events = new();

        private void Record(IWebBrowser control, IBrowser browser, string action, IFrame frame, IFrame next = null)
        {
            if (!ReferenceEquals(control, owner) || browser.Identifier != browserId ||
                !Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) action = "wrong-owner";
            events.Enqueue((action, frame?.Identifier, next?.Identifier));
        }

        public void OnFrameCreated(IWebBrowser control, IBrowser browser, IFrame frame) =>
            Record(control, browser, "created", frame);
        public void OnFrameAttached(IWebBrowser control, IBrowser browser, IFrame frame, bool reattached) =>
            Record(control, browser, reattached ? "reattached" : "attached", frame);
        public void OnFrameDetached(IWebBrowser control, IBrowser browser, IFrame frame) =>
            Record(control, browser, "detached", frame);
        public void OnMainFrameChanged(IWebBrowser control, IBrowser browser, IFrame oldFrame, IFrame newFrame) =>
            Record(control, browser, "changed", oldFrame, newFrame);

        internal async Task VerifyAsync(string url, List<string> results)
        {
            using var current = owner.GetBrowser().MainFrame;
            using var child = owner.GetBrowser().GetFrameByName("command-target");
            string before = current.Identifier, removed = child.Identifier;
            await current.EvaluateScriptAsync("document.querySelector('iframe[name=command-target]').remove()");
            var target = new UriBuilder(url) { Host = "localhost", Path = "/frame-delay", Query = "transition" };
            var load = await owner.LoadUrlAsync(target.Uri.AbsoluteUri).WaitAsync(TimeSpan.FromSeconds(10));
            using var replacement = owner.GetBrowser().MainFrame;
            string after = replacement.Identifier;
            // The load task can finish before the new renderer reports its attachment.
            for (int i = 0; load.Success && i < 200 && !events.Any(e => e.Action == "attached" && e.Id == after); i++)
                await Task.Delay(25);
            var trace = events.ToArray();
            string[] Events(string id) => trace.Where(e => e.Id == id).Select(e => e.Action).ToArray();
            if (!load.Success || child.IsValid || before == after || current.IsValid || !replacement.IsValid ||
                trace.Any(e => e.Action == "wrong-owner") ||
                !Events(removed).SequenceEqual(new[] { "created", "attached", "detached" }) ||
                trace.Count(e => e == ("changed", before, after)) != 1 ||
                !Events(before).Contains("detached") || !Events(after).Contains("attached"))
                throw new InvalidOperationException($"Frame transition {before} -> {after}, child {removed}: " +
                    string.Join(" ", trace));
            results.Add("frame.transition");
        }
    }
}
