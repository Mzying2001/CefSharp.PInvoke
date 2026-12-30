using Backend.Cef.Interop;
using CefSharp.Enums;
using System;
using System.Collections.Generic;

namespace CefSharp.Core
{
    internal sealed unsafe class SchemeRegistrar(nint pointer, Dictionary<string, cef_scheme_options_t> registered)
        : ISchemeRegistrar, IDisposable
    {
        public bool AddCustomScheme(string schemeName, SchemeOptions schemeOptions)
        {
            lock (registered)
            {
                ObjectDisposedException.ThrowIf(pointer == 0, this);
                string name = schemeName.ToLowerInvariant();
                if (name.Length == 0 || name[0] is < 'a' or > 'z' || registered.ContainsKey(name)) { return false; }
                foreach (char c in name)
                {
                    if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.')) { return false; }
                }
                fixed (char* buffer = name)
                {
                    var text = CefStrings.Borrow(buffer, name.Length);
                    var registrar = (cef_scheme_registrar_t*)pointer;
                    if (registrar->add_custom_scheme_fn(pointer, (nint)(&text), (int)schemeOptions) == 0) { return false; }
                }
                registered.Add(name, (cef_scheme_options_t)schemeOptions);
                return true;
            }
        }

        public void Dispose()
        {
            lock (registered) { pointer = 0; }
        }
    }
}
