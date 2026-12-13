using CefSharp.Internals;
using System.IO;

namespace CefSharp.Core
{
    public sealed class CefSettingsBase
    {
        public CommandLineArgDictionary CefCommandLineArgs { get; } = new();
        public bool CommandLineArgsDisabled { get; set; }
        public bool ExternalMessagePump { get; set; }
        public bool MultiThreadedMessageLoop { get; set; } = true;
        private static readonly string RuntimeDirectory = Path.GetDirectoryName(typeof(CefSettingsBase).Assembly.Location)!;
        private static readonly string HelperDirectory = Path.Combine(RuntimeDirectory, "subprocess");

        // Direct builds stage CEF beside the adapter. Packages share the helper's CEF installation.
        internal static string InstallationDirectory => File.Exists(Path.Combine(RuntimeDirectory, "libcef.dll"))
            ? RuntimeDirectory : HelperDirectory;

        public string BrowserSubprocessPath { get; set; } = Backend.Platform.WindowsSandbox.GetInfo() == 0
            ? Path.Combine(HelperDirectory, "Backend.Subprocess.exe") : System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
        public string CachePath { get; set; } = string.Empty;
        public string RootCachePath { get; set; } = string.Empty;
        public string Locale { get; set; } = string.Empty;
        public string LocalesDirPath { get; set; } = string.Empty;
        public string ResourcesDirPath { get; set; } = string.Empty;
        public string LogFile { get; set; } = string.Empty;
        public LogSeverity LogSeverity { get; set; }
        public int UncaughtExceptionStackSize { get; set; }
        public int RemoteDebuggingPort { get; set; }
        public bool WindowlessRenderingEnabled { get; set; }
        public bool PersistSessionCookies { get; set; }
        public uint BackgroundColor { get; set; }
    }
}
