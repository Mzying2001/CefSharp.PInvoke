using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeMenu(nint pointer) : IMenuModel, IDisposable
    {
        private readonly List<RuntimeMenu> children = new();
        private nint handle = pointer;
        private nint Self => handle != 0 ? handle : throw new ObjectDisposedException(nameof(IMenuModel));
        private cef_menu_model_t* Model => (cef_menu_model_t*)Self;
        public int Count => checked((int)Model->get_count_fn(Self));

        public void Dispose()
        {
            foreach (var child in children) { child.Dispose(); }
            if (handle != 0) { CefReference.Release(handle); }
            handle = 0;
        }

        private IMenuModel? Child(nint value)
        {
            if (value == 0) { return null; }
            var child = new RuntimeMenu(value);
            children.Add(child);
            return child;
        }

        public bool Clear() =>
            Model->clear_fn(Self) != 0;
        public string? GetLabelAt(int index) =>
            CefStrings.TakeUserFree(Model->get_label_at_fn(Self, (nuint)index));
        public CefMenuCommand GetCommandIdAt(int index) =>
            (CefMenuCommand)Model->get_command_id_at_fn(Self, (nuint)index);
        public bool Remove(CefMenuCommand commandId) =>
            Model->remove_fn(Self, (int)commandId) != 0;
        public bool AddItem(CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->add_item_fn(Self, (int)commandId, (nint)(&text)) != 0;
            }
        }
        public bool AddSeparator() =>
            Model->add_separator_fn(Self) != 0;
        public bool AddCheckItem(CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->add_check_item_fn(Self, (int)commandId, (nint)(&text)) != 0;
            }
        }
        public bool AddRadioItem(CefMenuCommand commandId, string label, int groupId)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->add_radio_item_fn(Self, (int)commandId, (nint)(&text), groupId) != 0;
            }
        }
        public IMenuModel? AddSubMenu(CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Child(Model->add_sub_menu_fn(Self, (int)commandId, (nint)(&text)));
            }
        }
        public bool InsertSeparatorAt(int index) =>
            Model->insert_separator_at_fn(Self, (nuint)index) != 0;
        public bool InsertItemAt(int index, CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->insert_item_at_fn(Self, (nuint)index, (int)commandId, (nint)(&text)) != 0;
            }
        }
        public bool InsertCheckItemAt(int index, CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->insert_check_item_at_fn(Self, (nuint)index, (int)commandId, (nint)(&text)) != 0;
            }
        }
        public bool InsertRadioItemAt(int index, CefMenuCommand commandId, string label, int groupId)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->insert_radio_item_at_fn(Self, (nuint)index, (int)commandId, (nint)(&text), groupId) != 0;
            }
        }
        public IMenuModel? InsertSubMenuAt(int index, CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Child(Model->insert_sub_menu_at_fn(Self, (nuint)index, (int)commandId, (nint)(&text)));
            }
        }
        public bool RemoveAt(int index) =>
            Model->remove_at_fn(Self, (nuint)index) != 0;
        public int GetIndexOf(CefMenuCommand commandId) =>
            Model->get_index_of_fn(Self, (int)commandId);
        public bool SetCommandIdAt(int index, CefMenuCommand commandId) =>
            Model->set_command_id_at_fn(Self, (nuint)index, (int)commandId) != 0;
        public string? GetLabel(CefMenuCommand commandId) =>
            CefStrings.TakeUserFree(Model->get_label_fn(Self, (int)commandId));
        public bool SetLabel(CefMenuCommand commandId, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->set_label_fn(Self, (int)commandId, (nint)(&text)) != 0;
            }
        }
        public bool SetLabelAt(int index, string label)
        {
            fixed (char* buffer = label)
            {
                var text = CefStrings.Borrow(buffer, label?.Length ?? 0);
                return Model->set_label_at_fn(Self, (nuint)index, (nint)(&text)) != 0;
            }
        }
        public MenuItemType GetType(CefMenuCommand commandId) =>
            (MenuItemType)Model->get_type_fn(Self, (int)commandId);
        public MenuItemType GetTypeAt(int index) =>
            (MenuItemType)Model->get_type_at_fn(Self, (nuint)index);
        public int GetGroupId(CefMenuCommand commandId) =>
            Model->get_group_id_fn(Self, (int)commandId);
        public int GetGroupIdAt(int index) =>
            Model->get_group_id_at_fn(Self, (nuint)index);
        public bool SetGroupId(CefMenuCommand commandId, int groupId) =>
            Model->set_group_id_fn(Self, (int)commandId, groupId) != 0;
        public bool SetGroupIdAt(int index, int groupId) =>
            Model->set_group_id_at_fn(Self, (nuint)index, groupId) != 0;
        public IMenuModel? GetSubMenu(CefMenuCommand commandId) =>
            Child(Model->get_sub_menu_fn(Self, (int)commandId));
        public IMenuModel? GetSubMenuAt(int index) =>
            Child(Model->get_sub_menu_at_fn(Self, (nuint)index));
        public bool IsVisible(CefMenuCommand commandId) =>
            Model->is_visible_fn(Self, (int)commandId) != 0;
        public bool IsVisibleAt(int index) =>
            Model->is_visible_at_fn(Self, (nuint)index) != 0;
        public bool SetVisible(CefMenuCommand commandId, bool visible) =>
            Model->set_visible_fn(Self, (int)commandId, visible ? 1 : 0) != 0;
        public bool SetVisibleAt(int index, bool visible) =>
            Model->set_visible_at_fn(Self, (nuint)index, visible ? 1 : 0) != 0;
        public bool IsEnabled(CefMenuCommand commandId) =>
            Model->is_enabled_fn(Self, (int)commandId) != 0;
        public bool IsEnabledAt(int index) =>
            Model->is_enabled_at_fn(Self, (nuint)index) != 0;
        public bool SetEnabled(CefMenuCommand commandId, bool enabled) =>
            Model->set_enabled_fn(Self, (int)commandId, enabled ? 1 : 0) != 0;
        public bool SetEnabledAt(int index, bool enabled) =>
            Model->set_enabled_at_fn(Self, (nuint)index, enabled ? 1 : 0) != 0;
        public bool IsChecked(CefMenuCommand commandId) =>
            Model->is_checked_fn(Self, (int)commandId) != 0;
        public bool IsCheckedAt(int index) =>
            Model->is_checked_at_fn(Self, (nuint)index) != 0;
        public bool SetChecked(CefMenuCommand commandId, bool isChecked) =>
            Model->set_checked_fn(Self, (int)commandId, isChecked ? 1 : 0) != 0;
        public bool SetCheckedAt(int index, bool isChecked) =>
            Model->set_checked_at_fn(Self, (nuint)index, isChecked ? 1 : 0) != 0;
        public bool HasAccelerator(CefMenuCommand commandId) =>
            Model->has_accelerator_fn(Self, (int)commandId) != 0;
        public bool HasAcceleratorAt(int index) =>
            Model->has_accelerator_at_fn(Self, (nuint)index) != 0;
        public bool SetAccelerator(CefMenuCommand commandId, int keyCode, bool shiftPressed, bool ctrlPressed, bool altPressed) =>
            Model->set_accelerator_fn(Self, (int)commandId, keyCode, shiftPressed ? 1 : 0, ctrlPressed ? 1 : 0, altPressed ? 1 : 0) != 0;
        public bool SetAcceleratorAt(int index, int keyCode, bool shiftPressed, bool ctrlPressed, bool altPressed) =>
            Model->set_accelerator_at_fn(Self, (nuint)index, keyCode, shiftPressed ? 1 : 0, ctrlPressed ? 1 : 0, altPressed ? 1 : 0) != 0;
        public bool RemoveAccelerator(CefMenuCommand commandId) =>
            Model->remove_accelerator_fn(Self, (int)commandId) != 0;
        public bool RemoveAcceleratorAt(int index) =>
            Model->remove_accelerator_at_fn(Self, (nuint)index) != 0;
        public bool GetAccelerator(CefMenuCommand commandId, out int keyCode, out bool shiftPressed, out bool ctrlPressed, out bool altPressed)
        {
            int k = 0, s = 0, c = 0, a = 0;
            bool found = Model->get_accelerator_fn(Self, (int)commandId, (nint)(&k), (nint)(&s), (nint)(&c), (nint)(&a)) != 0;
            keyCode = k;
            shiftPressed = s != 0;
            ctrlPressed = c != 0;
            altPressed = a != 0;
            return found;
        }
        public bool GetAcceleratorAt(int index, out int keyCode, out bool shiftPressed, out bool ctrlPressed, out bool altPressed)
        {
            int k = 0, s = 0, c = 0, a = 0;
            bool found = Model->get_accelerator_at_fn(Self, (nuint)index, (nint)(&k), (nint)(&s), (nint)(&c), (nint)(&a)) != 0;
            keyCode = k;
            shiftPressed = s != 0;
            ctrlPressed = c != 0;
            altPressed = a != 0;
            return found;
        }
    }

    internal sealed unsafe class RuntimeMenuParams(nint pointer) : IContextMenuParams
    {
        private nint handle = pointer;
        private nint Self => handle != 0 ? handle : throw new ObjectDisposedException(nameof(IContextMenuParams));
        private cef_context_menu_params_t* Params => (cef_context_menu_params_t*)Self;
        public bool IsDisposed => handle == 0;

        public void Dispose()
        {
            if (handle != 0) { CefReference.Release(handle); }
            handle = 0;
        }

        public List<string> DictionarySuggestions
        {
            get
            {
                using var values = new CefStringContainer(CefStringContainerKind.List);
                Params->get_dictionary_suggestions_fn(Self, values.Handle);
                var result = new List<string>();
                for (int i = 0; i < values.Count; i++) { result.Add(values.GetValue(i)); }
                return result;
            }
        }

        public int YCoord => Params->get_ycoord_fn(Self);
        public int XCoord => Params->get_xcoord_fn(Self);
        public ContextMenuType TypeFlags => (ContextMenuType)Params->get_type_flags_fn(Self);
        public string? LinkUrl => CefStrings.TakeUserFree(Params->get_link_url_fn(Self));
        public string? UnfilteredLinkUrl => CefStrings.TakeUserFree(Params->get_unfiltered_link_url_fn(Self));
        public string? SourceUrl => CefStrings.TakeUserFree(Params->get_source_url_fn(Self));
        public bool HasImageContents => Params->has_image_contents_fn(Self) != 0;
        public string? PageUrl => CefStrings.TakeUserFree(Params->get_page_url_fn(Self));
        public string? FrameUrl => CefStrings.TakeUserFree(Params->get_frame_url_fn(Self));
        public string? FrameCharset => CefStrings.TakeUserFree(Params->get_frame_charset_fn(Self));
        public ContextMenuMediaType MediaType => (ContextMenuMediaType)Params->get_media_type_fn(Self);
        public ContextMenuMediaState MediaStateFlags => (ContextMenuMediaState)Params->get_media_state_flags_fn(Self);
        public string? SelectionText => CefStrings.TakeUserFree(Params->get_selection_text_fn(Self));
        public string? MisspelledWord => CefStrings.TakeUserFree(Params->get_misspelled_word_fn(Self));
        public bool IsEditable => Params->is_editable_fn(Self) != 0;
        public bool IsSpellCheckEnabled => Params->is_spell_check_enabled_fn(Self) != 0;
        public ContextMenuEditState EditStateFlags => (ContextMenuEditState)Params->get_edit_state_flags_fn(Self);
        public bool IsCustomMenu => Params->is_custom_menu_fn(Self) != 0;
    }
 
    internal abstract class RuntimeContinuation(nint pointer) : IDisposable
    {
        private CefReference? reference = CefReference.Take(pointer);
        public bool IsDisposed => Volatile.Read(ref reference) == null;
        public void Dispose()
        {
            Interlocked.Exchange(ref reference, null)?.Dispose();
            GC.SuppressFinalize(this);
        }
        ~RuntimeContinuation() => Dispose();

        protected void Complete(Action<nint> action)
        {
            using var owned = Interlocked.Exchange(ref reference, null);
            owned?.Use(p => { action(p); return 0; });
            GC.SuppressFinalize(this);
        }
    }

    internal sealed unsafe class MenuContinuation(nint pointer) : RuntimeContinuation(pointer), IRunContextMenuCallback
    {
        public void Continue(CefMenuCommand commandId, CefEventFlags eventFlags) =>
            Complete(p => ((cef_run_context_menu_callback_t*)p)->cont_fn(p, (int)commandId, (cef_event_flags_t)eventFlags));
        public void Cancel() => Complete(p => ((cef_run_context_menu_callback_t*)p)->cancel_fn(p));
    }

    public sealed partial class ManagedCefBrowserAdapter
    {
        private sealed record Interaction(ManagedCefBrowserAdapter Adapter);

        private unsafe nint CreateContextMenuHandler()
        {
            if (IsDisposed || control.MenuHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_context_menu_handler_t>(new Interaction(this));
            var handler = (cef_context_menu_handler_t*)self;
            handler->on_before_context_menu = Marshal.GetFunctionPointerForDelegate(BeforeMenu);
            handler->run_context_menu = Marshal.GetFunctionPointerForDelegate(RunMenu);
            handler->on_context_menu_command = Marshal.GetFunctionPointerForDelegate(MenuCommand);
            handler->on_context_menu_dismissed = Marshal.GetFunctionPointerForDelegate(DismissMenu);
            return self;
        }

        private delegate void BeforeMenuCallback(nint self, nint browser, nint frame, nint parameters, nint model);
        private delegate int RunMenuCallback(nint self, nint browser, nint frame, nint parameters, nint model, nint callback);
        private delegate int MenuCommandCallback(nint self, nint browser, nint frame, nint parameters, int command, int flags);
        private delegate void DismissCallback(nint self, nint browser, nint frame);

        private static readonly BeforeMenuCallback BeforeMenu = (self, browser, frame, parameters, model) =>
            DispatchMenu(self, browser, frame, parameters, model, 0, null, 0);
        private static readonly RunMenuCallback RunMenu = (self, browser, frame, parameters, model, callback) =>
            DispatchMenu(self, browser, frame, parameters, model, callback, null, 0);
        private static readonly MenuCommandCallback MenuCommand = (self, browser, frame, parameters, command, flags) =>
            DispatchMenu(self, browser, frame, parameters, 0, 0, command, flags);
        private static readonly DismissCallback DismissMenu = (self, browser, frame) =>
            DispatchMenu(self, browser, frame, 0, 0, 0, null, 0);

        private static int DispatchMenu(nint self, nint browser, nint frame, nint parameters, nint model,
            nint callback, int? command, int flags)
        {
            using var native = CefReference.Take(browser);
            using var source = CefReference.Take(frame);
            using var args = parameters == 0 ? null : new RuntimeMenuParams(parameters);
            using var menu = model == 0 ? null : new RuntimeMenu(model);
            var continuation = callback == 0 ? null : new MenuContinuation(callback);
            int result = CefCallbackObject.Invoke<Interaction, int>(self, "context menu", browser, state =>
            {
                var adapter = state.Adapter;
                var view = adapter.Control;
                if (adapter.IsDisposed || adapter.FindBrowser(browser) is not RuntimeBrowser target ||
                    view.MenuHandler is not IContextMenuHandler handler) { return 0; }
                using var current = new RuntimeFrame(target, CefReference.Retain(frame));
                if (args == null) { handler.OnContextMenuDismissed(view, target, current); }
                else if (command.HasValue)
                    return handler.OnContextMenuCommand(view, target, current, args, (CefMenuCommand)command.Value,
                        (CefEventFlags)flags) ? 1 : 0;
                else if (continuation != null)
                    return handler.RunContextMenu(view, target, current, args, menu!, continuation) ? 1 : 0;
                else { handler.OnBeforeContextMenu(view, target, current, args, menu!); }
                return 0;
            }, 0);
            if (result == 0) { continuation?.Dispose(); }
            return result;
        }

        private IWebBrowser Control => control;
    }
}
