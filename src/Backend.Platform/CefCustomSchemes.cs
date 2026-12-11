using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Backend.Platform
{
    internal static unsafe class CefCustomSchemes
    {
        private const string Switch = "cef-pinvoke-custom-schemes";
        private const string Argument = "--" + Switch + "=";

        internal static Dictionary<string, cef_scheme_options_t>? FromChildArguments(string[] args)
        {
            foreach (string argument in args)
            {
                if (argument == "--") { break; }
                if (!argument.StartsWith(Argument, StringComparison.Ordinal)) { continue; }
                var schemes = new Dictionary<string, cef_scheme_options_t>(StringComparer.Ordinal);
                foreach (string definition in argument.Substring(Argument.Length).Split(','))
                {
                    int separator = definition.IndexOf(':');
                    if (separator <= 0 || !int.TryParse(definition.Substring(separator + 1), NumberStyles.None,
                        CultureInfo.InvariantCulture, out int options))
                    {
                        throw new ArgumentException("Invalid CEF helper scheme definition.");
                    }
                    schemes.Add(definition.Substring(0, separator), (cef_scheme_options_t)options);
                }
                return schemes;
            }
            return null;
        }

        internal static Dictionary<string, cef_scheme_options_t>? Snapshot(IReadOnlyDictionary<string, cef_scheme_options_t>? schemes)
        {
            if (schemes == null || schemes.Count == 0) { return null; }
            var result = new Dictionary<string, cef_scheme_options_t>(StringComparer.Ordinal);
            foreach (var scheme in schemes)
            {
                string name = scheme.Key;
                if (name.Length == 0 || name[0] < 'a' || name[0] > 'z' ||
                    name.Any(character => !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '-' or '.')))
                {
                    throw new ArgumentException($"Invalid CEF scheme '{name}'.", nameof(schemes));
                }
                result.Add(name, scheme.Value);
            }
            return result;
        }

        internal static void AppendToChild(nint command, IReadOnlyDictionary<string, cef_scheme_options_t> schemes)
        {
            string value = string.Join(",", schemes.Select(scheme => scheme.Key + ":" + ((int)scheme.Value).ToString(CultureInfo.InvariantCulture)));
            fixed (char* name = Switch, text = value)
            {
                var key = CefStrings.Borrow(name, Switch.Length);
                var serialized = CefStrings.Borrow(text, value.Length);
                ((cef_command_line_t*)command)->append_switch_with_value_fn(command, (nint)(&key), (nint)(&serialized));
            }
        }

        internal static void Register(nint registrar, IReadOnlyDictionary<string, cef_scheme_options_t> schemes)
        {
            foreach (var scheme in schemes)
            {
                fixed (char* name = scheme.Key)
                {
                    var text = CefStrings.Borrow(name, scheme.Key.Length);
                    if (((cef_scheme_registrar_t*)registrar)->add_custom_scheme_fn(registrar, (nint)(&text), (int)scheme.Value) == 0)
                    {
                        throw new InvalidOperationException($"CEF rejected scheme '{scheme.Key}'.");
                    }
                }
            }
        }
    }
}
