using Backend.Cef;
using Backend.Cef.Interop;
using System;

namespace Backend.Ipc
{
    internal sealed unsafe class BindingSettings(bool enabled, string name, string[] origins, object?[] legacyObjects)
    {
        private const string Key = "Backend.ScriptBinding";
        internal static BindingSettings Default { get; } = new(true, string.Empty, Array.Empty<string>(), Array.Empty<object?>());
        internal bool FocusedNodeChanged { get; init; }
        internal bool Enabled { get; } = enabled;
        internal string Name { get; } = name;
        internal object?[] LegacyObjects { get; } = legacyObjects;

        internal bool Allows(string url)
        {
            if (!Enabled) { return false; }
            if (origins.Length == 0) { return true; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) { return false; }
            string origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            return Array.Exists(origins, allowed => string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase));
        }

        internal CefReference CreateExtraInfo()
        {
            var info = CefReference.Take(NativeMethods.cef_dictionary_value_create());
            try
            {
                using var fields = CefReference.Take(NativeMethods.cef_list_value_create());
                fields.Use(list =>
                {
                    var values = new MessageList(list);
                    values.Resize(3 + origins.Length);
                    values.SetBool(0, Enabled);
                    values.SetString(1, Name);
                    ScriptValue.Write(values, 2, LegacyObjects);
                    for (int i = 0; i < origins.Length; i++) { values.SetString(3 + i, origins[i]); }
                    return info.Use(pointer =>
                    {
                        const string focus = "Backend.FocusedNodeChanged";
                        fixed (char* nameBuffer = focus)
                        {
                            var nameKey = CefStrings.Borrow(nameBuffer, focus.Length);
                            ((cef_dictionary_value_t*)pointer)->set_bool_fn(pointer, (nint)(&nameKey), FocusedNodeChanged ? 1 : 0);
                        }
                        fixed (char* text = Key)
                        {
                            var key = CefStrings.Borrow(text, Key.Length);
                            CefReference.AddRef(list);
                            if (((cef_dictionary_value_t*)pointer)->set_list_fn(pointer, (nint)(&key), list) == 0)
                            {
                                throw new InvalidOperationException("CEF could not store JavaScript binding settings.");
                            }
                        }
                        return 0;
                    });
                });
                return info;
            }
            catch
            {
                info.Dispose();
                throw;
            }
        }

        internal static BindingSettings ReadExtraInfo(nint info)
        {
            if (info == 0) { return Default; }
            fixed (char* text = Key)
            {
                var key = CefStrings.Borrow(text, Key.Length);
                nint list = ((cef_dictionary_value_t*)info)->get_list_fn(info, (nint)(&key));
                if (list == 0) { return Default; }
                using var fields = CefReference.Take(list);
                var values = new MessageList(list);
                var origins = new string[values.Count - 3];
                for (int i = 0; i < origins.Length; i++) { origins[i] = values.String(3 + i); }
                var legacy = (System.Collections.Generic.List<object?>)ScriptValue.Read(values, 2)!;
                const string focus = "Backend.FocusedNodeChanged";
                fixed (char* nameBuffer = focus)
                {
                    var nameKey = CefStrings.Borrow(nameBuffer, focus.Length);
                    return new BindingSettings(values.Bool(0), values.String(1), origins, legacy.ToArray())
                    {
                        FocusedNodeChanged = ((cef_dictionary_value_t*)info)->get_bool_fn(info, (nint)(&nameKey)) != 0
                    };
                }
            }
        }
    }
}
