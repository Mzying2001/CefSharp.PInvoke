using CefSharp;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class MenuProbe(bool cancel) : IContextMenuHandler
    {
        private const CefMenuCommand Item = (CefMenuCommand)26501;
        private const CefMenuCommand Check = (CefMenuCommand)26502;
        private const CefMenuCommand Radio = (CefMenuCommand)26503;
        private const CefMenuCommand More = (CefMenuCommand)26504;
        private const CefMenuCommand Other = (CefMenuCommand)26505;
        private readonly TaskCompletionSource<bool> dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IContextMenuParams snapshot;
        private IRunContextMenuCallback continuation;
        private bool selected;

        private static void Require(bool success, string name)
        {
            if (!success) throw new InvalidOperationException("Context menu: " + name);
        }

        private static void Edit(IMenuModel model)
        {
            Require(model.Clear() && model.Count == 0, "clear");
            Require(model.AddItem(Item, "Open") && model.AddSeparator() && model.AddCheckItem(Check, "Check") &&
                model.AddRadioItem(Radio, "Radio", 12), "add");
            var child = model.AddSubMenu(More, "More");
            Require(child.AddItem(Other, "Child") && model.GetSubMenu(More).GetLabelAt(0) == "Child" &&
                model.GetSubMenuAt(4).Count == 1 && model.GetType(More) == MenuItemType.SubMenu &&
                model.GetTypeAt(1) == MenuItemType.Separator, "submenu");
            Require(model.Remove(Item) && model.RemoveAt(0) && model.Remove(Check) && model.Remove(Radio) &&
                model.Remove(More) && model.Count == 0, "remove");
            Require(model.InsertItemAt(0, Other, "One") && model.InsertCheckItemAt(1, Check, "Two") &&
                model.InsertRadioItemAt(2, Radio, "Three", 11) && model.InsertSeparatorAt(3) &&
                model.InsertSubMenuAt(4, More, "Four").Count == 0, "insert");
            Require(model.SetCommandIdAt(0, Item) && model.GetIndexOf(Item) == 0 && model.GetCommandIdAt(0) == Item &&
                model.SetLabel(Item, "打开") && model.GetLabelAt(0) == "打开" && model.SetLabelAt(0, "Open") &&
                model.GetLabel(Item) == "Open", "identity and label");
            Require(model.SetGroupId(Radio, 20) && model.GetGroupIdAt(2) == 20 &&
                model.SetGroupIdAt(2, 21) && model.GetGroupId(Radio) == 21, "radio group");
            Require(model.SetVisible(Radio, false) && !model.IsVisibleAt(2) &&
                model.SetVisibleAt(2, true) && model.IsVisible(Radio), "visibility");
            Require(model.SetEnabled(Check, false) && !model.IsEnabledAt(1) &&
                model.SetEnabledAt(1, true) && model.IsEnabled(Check), "enabled");
            Require(model.SetChecked(Check, true) && model.IsCheckedAt(1) &&
                model.SetCheckedAt(1, false) && !model.IsChecked(Check), "checked");
            Require(model.SetAccelerator(Item, 65, false, true, false) && model.HasAcceleratorAt(0) &&
                model.GetAcceleratorAt(0, out int key, out bool shift, out bool ctrl, out bool alt) &&
                key == 65 && !shift && ctrl && !alt && model.RemoveAcceleratorAt(0) && !model.HasAccelerator(Item),
                "remove accelerator at index");
            Require(model.SetAcceleratorAt(0, 66, true, false, true) && model.HasAccelerator(Item) &&
                model.GetAccelerator(Item, out key, out shift, out ctrl, out alt) && key == 66 && shift && !ctrl &&
                alt && model.RemoveAccelerator(Item) && !model.HasAcceleratorAt(0), "remove accelerator by id");
        }

        public void OnBeforeContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model)
        {
            snapshot = parameters;
            try
            {
                Require(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && !parameters.IsDisposed &&
                    frame.IsMain && parameters.PageUrl == frame.Url && parameters.FrameUrl == frame.Url &&
                    parameters.TypeFlags.HasFlag(ContextMenuType.Link) && parameters.LinkUrl == "https://fixture.invalid/menu" &&
                    parameters.UnfilteredLinkUrl == parameters.LinkUrl && !parameters.IsEditable && !parameters.IsCustomMenu &&
                    !parameters.HasImageContents && string.IsNullOrEmpty(parameters.SourceUrl) &&
                    string.IsNullOrEmpty(parameters.SelectionText) && string.IsNullOrEmpty(parameters.MisspelledWord) &&
                    parameters.MediaType == 0 && parameters.MediaStateFlags == 0 &&
                    (parameters.EditStateFlags & ContextMenuEditState.CanCut) == 0 &&
                    !parameters.IsSpellCheckEnabled && string.Equals(parameters.FrameCharset, "utf-8", StringComparison.OrdinalIgnoreCase) &&
                    parameters.DictionarySuggestions.Count == 0 && parameters.XCoord == 20 && parameters.YCoord == 20,
                    $"parameters {parameters.TypeFlags} {parameters.FrameUrl} {parameters.LinkUrl} {parameters.XCoord},{parameters.YCoord} {parameters.FrameCharset}/{parameters.MediaType}/{parameters.MediaStateFlags}/{parameters.IsSpellCheckEnabled}");
                Edit(model);
            }
            catch (Exception error) { dismissed.TrySetException(error); }
        }

        public bool RunContextMenu(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback)
        {
            continuation = callback;
            if (cancel || dismissed.Task.IsCompleted || model.Count != 5) callback.Cancel();
            else Cef.UIThreadTaskFactory.StartNew(() => callback.Continue(Item, CefEventFlags.None));
            return true;
        }

        public bool OnContextMenuCommand(IWebBrowser view, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, CefMenuCommand command, CefEventFlags flags)
        {
            selected = command == Item && parameters.LinkUrl == "https://fixture.invalid/menu";
            return true;
        }

        public void OnContextMenuDismissed(IWebBrowser view, IBrowser browser, IFrame frame) =>
            dismissed.TrySetResult(selected);

        internal static async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            var previous = view.MenuHandler;

            try
            {
                var setup = await view.EvaluateScriptAsync("""
                    (() => {
                        const a = document.createElement('a');
                        a.href = 'https://fixture.invalid/menu';
                        a.id = 'menu-probe';
                        a.textContent = 'Menu';
                        a.style = 'position:fixed;inset:0;z-index:2147483647;background:white';
                        document.body.appendChild(a);
                        return document.elementFromPoint(20,20) === a;
                    })()
                    """);
                Require(setup.Result is true, "link target");
                var host = view.GetBrowser().GetHost();
                foreach (bool cancel in new[] { true, false })
                {
                    var probe = new MenuProbe(cancel);
                    view.MenuHandler = probe;
                    Require(ReferenceEquals(view.MenuHandler, probe), "handler assignment");
                    await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        var point = new MouseEvent(20, 20, CefEventFlags.None);
                        host.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                        host.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
                    });
                    Require(await probe.dismissed.Task.WaitAsync(TimeSpan.FromSeconds(6)) == !cancel, "command delivery");
                    Require(await Cef.UIThreadTaskFactory.StartNew(() => probe.snapshot.IsDisposed &&
                        probe.continuation.IsDisposed), "callback disposal");
                }
            }
            finally
            {
                view.MenuHandler = previous;
                await view.EvaluateScriptAsync("document.getElementById('menu-probe')?.remove()");
            }
            Require(ReferenceEquals(view.MenuHandler, previous), "handler restore");
            results.Add("menu.link");
        }
    }
}
