using Backend.Cef.Interop;
using CefSharp.Internals;
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace CefSharp.Core
{
    public static unsafe partial class Cef
    {
        private static void LoadLibrary() => CefLibrary.Load(CefSettingsBase.InstallationDirectory);

        /// <summary>Gets the Chromium version in the locked CEF distribution.</summary>
        public static string ChromiumVersion => NativeMethods.CefVersion.Split("chromium-")[1];

        /// <summary>Reads the native API hash for a version and entry.</summary>
        public static string ApiHash(int version, int entry)
        {
            LoadLibrary();
            return Marshal.PtrToStringAnsi(NativeMethods.cef_api_hash(version, entry)) ?? string.Empty;
        }

        /// <summary>Packs the alpha, red, green and blue channels.</summary>
        public static uint ColorSetARGB(uint a, uint r, uint g, uint b) => a << 24 | r << 16 | g << 8 | b;

        /// <summary>Checks whether the process runs on Windows 10 or later.</summary>
        public static bool IsWindows10OrGreaterEx()
        {
#if CEF_WINDOWS
            // Match VersionHelpers.h, including the executable's compatibility manifest.
            const uint major = 2, minor = 1, servicePack = 32;
            const byte atLeast = 3;
            ulong mask = VerSetConditionMask(0, major, atLeast);
            mask = VerSetConditionMask(mask, minor, atLeast);
            mask = VerSetConditionMask(mask, servicePack, atLeast);
            var version = new VersionInfo { Size = (uint)sizeof(VersionInfo), Major = 10 };
            return VerifyVersionInfoW(&version, major | minor | servicePack, mask) != 0;
#else
            return false;
#endif
        }

#if CEF_WINDOWS
        [StructLayout(LayoutKind.Sequential, Size = 284)]
        private struct VersionInfo
        {
            internal uint Size;
            internal uint Major;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int VerifyVersionInfoW(VersionInfo* version, uint types, ulong mask);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern ulong VerSetConditionMask(ulong mask, uint type, byte condition);
#endif

        /// <summary>Parses a URL using Chromium, returning null for invalid inputs.</summary>
        public static UrlParts? ParseUrl(string? url)
        {
            if (string.IsNullOrEmpty(url)) { return null; }
            LoadLibrary();
            fixed (char* buffer = url)
            {
                var input = CefStrings.Borrow(buffer, url.Length);
                var parts = new cef_urlparts_t { size = (nuint)sizeof(cef_urlparts_t) };
                try
                {
                    if (NativeMethods.cef_parse_url((nint)(&input), (nint)(&parts)) == 0) { return null; }
                    return new UrlParts
                    {
                        Spec = CefStrings.Read(&parts.spec),
                        Scheme = CefStrings.Read(&parts.scheme),
                        Username = CefStrings.Read(&parts.username),
                        Password = CefStrings.Read(&parts.password),
                        Host = CefStrings.Read(&parts.host),
                        Port = int.TryParse(CefStrings.Read(&parts.port), out int port) ? port : null,
                        Origin = CefStrings.Read(&parts.origin),
                        Path = CefStrings.Read(&parts.path),
                        Query = CefStrings.Read(&parts.query),
                        Fragment = CefStrings.Read(&parts.fragment)
                    };
                }
                finally
                {
                    Clear(&parts.spec);
                    Clear(&parts.scheme);
                    Clear(&parts.username);
                    Clear(&parts.password);
                    Clear(&parts.host);
                    Clear(&parts.port);
                    Clear(&parts.origin);
                    Clear(&parts.path);
                    Clear(&parts.query);
                    Clear(&parts.fragment);
                }
            }
        }

        /// <summary>Looks up the native MIME type and falls back to custom mappings.</summary>
        public static string GetMimeType(string extension)
        {
            ArgumentNullException.ThrowIfNull(extension);
            if (extension.StartsWith('.')) { extension = extension.Substring(1); }
            LoadLibrary();
            fixed (char* buffer = extension)
            {
                var input = CefStrings.Borrow(buffer, extension.Length);
                string? mime = CefStrings.TakeUserFree(NativeMethods.cef_get_mime_type((nint)(&input)));
                return string.IsNullOrEmpty(mime) ? MimeTypeMapping.GetCustomMapping(extension) : mime;
            }
        }

        /// <summary>Gets whether CEF crash reporting is active.</summary>
        public static bool CrashReportingEnabled
        {
            get
            {
                LoadLibrary();
                return NativeMethods.cef_crash_reporting_enabled() != 0;
            }
        }

        /// <summary>Updates a crash reporting key.</summary>
        public static void SetCrashKeyValue(string key, string value)
        {
            LoadLibrary();
            fixed (char* k = key, v = value)
            {
                var name = CefStrings.Borrow(k, key?.Length ?? 0);
                var text = CefStrings.Borrow(v, value?.Length ?? 0);
                NativeMethods.cef_set_crash_key_value((nint)(&name), (nint)(&text));
            }
        }

        /// <summary>Returns the native logging threshold.</summary>
        public static int GetMinLogLevel()
        {
            LoadLibrary();
            return NativeMethods.cef_get_min_log_level();
        }

        /// <summary>Maps a Chrome command name to its numeric identifier.</summary>
        public static int MapChromeCommandNameToId(string name)
        {
            if (string.IsNullOrEmpty(name)) { return -1; }
            LoadLibrary();
            fixed (byte* input = Encoding.UTF8.GetBytes(name + "\0"))
            {
                return NativeMethods.cef_id_for_command_id_name((nint)input);
            }
        }

        /// <summary>Allows requests from an origin to the specified target.</summary>
        public static bool AddCrossOriginWhitelistEntry(string sourceOrigin, string targetProtocol, string targetDomain,
            bool allowTargetSubdomains) => ChangeOrigin(sourceOrigin, targetProtocol, targetDomain, allowTargetSubdomains,
                NativeMethods.cef_add_cross_origin_whitelist_entry);

        /// <summary>Removes a previously allowed origin and target.</summary>
        public static bool RemoveCrossOriginWhitelistEntry(string sourceOrigin, string targetProtocol, string targetDomain,
            bool allowTargetSubdomains) => ChangeOrigin(sourceOrigin, targetProtocol, targetDomain, allowTargetSubdomains,
                NativeMethods.cef_remove_cross_origin_whitelist_entry);

        private static bool ChangeOrigin(string source, string protocol, string domain, bool subdomains,
            Func<nint, nint, nint, int, int> change)
        {
            LoadLibrary();
            fixed (char* s = source, p = protocol, d = domain)
            {
                var origin = CefStrings.Borrow(s, source?.Length ?? 0);
                var scheme = CefStrings.Borrow(p, protocol?.Length ?? 0);
                var host = CefStrings.Borrow(d, domain?.Length ?? 0);
                return change((nint)(&origin), (nint)(&scheme), (nint)(&host), subdomains ? 1 : 0) != 0;
            }
        }

        /// <summary>Removes all cross-origin exceptions.</summary>
        public static bool ClearCrossOriginWhitelist()
        {
            LoadLibrary();
            return NativeMethods.cef_clear_cross_origin_whitelist() != 0;
        }
    }
}
