using CefSharp.Internals;
using System.Collections.Generic;
using System.IO;

namespace CefSharp.Core
{
    /// <summary>Contains the process-wide settings applied when CEF starts.</summary>
    public sealed class CefSettingsBase : System.IDisposable
    {
        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~CefSettingsBase() => Dispose(false);

        /// <summary>Releases this managed settings snapshot.</summary>
        public void Dispose()
        {
            Dispose(true);
            System.GC.SuppressFinalize(this);
        }

#pragma warning disable CS0628 // The sealed official type exposes a protected disposal hook.
        /// <summary>Settings contain no unmanaged storage.</summary>
        protected void Dispose(bool disposing) { }
#pragma warning restore CS0628

        private readonly List<CefCustomScheme> schemes = new();

        /// <summary>Gets schemes and factories in registration order.</summary>
        public IEnumerable<CefCustomScheme> CefCustomSchemes => schemes;

        /// <summary>Adds a scheme definition for initialization.</summary>
        public void RegisterScheme(CefCustomScheme cefCustomScheme)
        {
            cefCustomScheme.SchemeName = cefCustomScheme.SchemeName.ToLowerInvariant();
            schemes.Add(cefCustomScheme);
        }

        /// <summary>Gets or sets whether only explicitly listed schemes may use cookies.</summary>
        public bool CookieableSchemesExcludeDefaults { get; set; }

        /// <summary>Gets or sets the V8 command-line flags.</summary>
        public string JavascriptFlags { get; set; } = string.Empty;

        /// <summary>Gets or sets the product token for the default user agent.</summary>
        public string UserAgentProduct { get; set; } = string.Empty;

        /// <summary>Gets or sets the complete user agent override.</summary>
        public string UserAgent { get; set; } = string.Empty;

        /// <summary>Gets or sets the ordered list of accepted languages.</summary>
        public string AcceptLanguageList { get; set; } = string.Empty;

        /// <summary>Gets or sets the comma-separated schemes that support cookies.</summary>
        public string CookieableSchemesList { get; set; } = string.Empty;

        /// <summary>Gets or sets the Chrome enterprise policy identifier.</summary>
        public string ChromePolicyId { get; set; } = string.Empty;

        /// <summary>Gets the custom command-line switches passed to CEF.</summary>
        public CommandLineArgDictionary CefCommandLineArgs { get; } = new();

        /// <summary>Gets or sets whether CEF ignores command-line arguments supplied to the application.</summary>
        public bool CommandLineArgsDisabled { get; set; }

        /// <summary>Gets or sets the request to use an external message pump. Enabled for the macOS AppKit loop.</summary>
        public bool ExternalMessagePump { get; set; } = System.OperatingSystem.IsMacOS();

        /// <summary>Gets or sets whether CEF runs its message loop on a dedicated thread. Enabled on Windows and Linux.</summary>
        public bool MultiThreadedMessageLoop { get; set; } = !System.OperatingSystem.IsMacOS();
#if CEF_WINDOWS
        private static readonly string RuntimeDirectory = Path.GetDirectoryName(typeof(CefSettingsBase).Assembly.Location)!;
        private static string HelperDirectory
        {
            get
            {
                string root = System.AppContext.BaseDirectory;
                if (Backend.Platform.WindowsSandbox.GetInfo() == 0) { return Path.Combine(root, "subprocess"); }
                string manifest = System.Environment.ProcessPath + ".cef";
                if (!File.Exists(manifest))
                {
                    throw new FileNotFoundException($"The {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} CEF subprocess apphost is missing: '{manifest}'.", manifest);
                }
                string directory = File.ReadAllText(manifest).Trim();
                if (directory != "subprocess") { throw new InvalidDataException($"Unexpected CEF directory in '{manifest}'."); }
                return Path.Combine(root, directory);
            }
        }

#endif

        /// <summary>Gets the directory from which the Runtime loads CEF.</summary>
        /// <remarks>Direct builds stage CEF beside the Runtime assembly. NuGet deployments share the helper's installation.</remarks>
#if CEF_WINDOWS
        internal static string InstallationDirectory => File.Exists(Path.Combine(RuntimeDirectory, "libcef.dll"))
            ? RuntimeDirectory : HelperDirectory;

        /// <summary>Gets or sets the browser subprocess path. A sandboxed package requires the current executable as the subprocess entry point.</summary>
        public string BrowserSubprocessPath { get; set; } = Backend.Platform.WindowsSandbox.GetInfo() == 0
            ? Path.Combine(HelperDirectory, "Backend.Subprocess.exe") : System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;

#else
        internal static string InstallationDirectory => Backend.Platform.CefProcess.InstallationRoot;

        /// <summary>Gets or sets the browser subprocess path for a windowless host.</summary>
        public string BrowserSubprocessPath { get; set; } = System.OperatingSystem.IsMacOS()
            ? string.Empty : Path.Combine(System.AppContext.BaseDirectory, "Backend.Subprocess");
#endif

        /// <summary>Gets or sets the cache directory for the global request context. An empty path keeps browser profile data in memory.</summary>
        public string CachePath { get; set; } = string.Empty;

        /// <summary>Gets or sets the root directory that contains the global and per-context cache paths.</summary>
        public string RootCachePath { get; set; } = string.Empty;

        /// <summary>Gets or sets the locale requested for CEF.</summary>
        public string Locale { get; set; } = string.Empty;

        /// <summary>Gets or sets the locale resource directory. An empty path selects the <c>locales</c> directory in the CEF installation.</summary>
        public string LocalesDirPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the CEF resource directory. An empty path selects the CEF installation directory.</summary>
        public string ResourcesDirPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the path to the CEF log file.</summary>
        public string LogFile { get; set; } = string.Empty;

        /// <summary>Gets or sets the minimum severity of CEF log messages.</summary>
        public LogSeverity LogSeverity { get; set; }

        /// <summary>Gets or sets the number of stack frames to capture for an uncaught JavaScript exception. Zero disables stack capture.</summary>
        public int UncaughtExceptionStackSize { get; set; }

        /// <summary>Gets or sets the TCP port for remote DevTools debugging. Zero leaves this setting disabled.</summary>
        public int RemoteDebuggingPort { get; set; }

        /// <summary>Gets or sets whether CEF supports creating windowless browsers.</summary>
        public bool WindowlessRenderingEnabled { get; set; }

        /// <summary>Gets or sets whether to persist session cookies in the global context when a disk cache is configured.</summary>
        public bool PersistSessionCookies { get; set; }

        /// <summary>Gets or sets the default browser background color as a packed ARGB value.</summary>
        public uint BackgroundColor { get; set; }
    }
}
