using CefSharp.Internals;

namespace CefSharp.Core
{
    public sealed class CefSettingsBase
    {
        public CommandLineArgDictionary CefCommandLineArgs { get; } = new();
        public bool CommandLineArgsDisabled { get; set; }
        public bool ExternalMessagePump { get; set; }
        public bool MultiThreadedMessageLoop { get; set; } = true;
        public string BrowserSubprocessPath { get; set; } = @"subprocess\Backend.Subprocess.exe";
        public string CachePath { get; set; } = string.Empty;
        public string RootCachePath { get; set; } = string.Empty;
        public string Locale { get; set; } = string.Empty;
        public string LocalesDirPath { get; set; } = string.Empty;
        public string ResourcesDirPath { get; set; } = string.Empty;
        public string LogFile { get; set; } = string.Empty;
        public LogSeverity LogSeverity { get; set; }
        public int RemoteDebuggingPort { get; set; }
        public bool WindowlessRenderingEnabled { get; set; }
        public bool PersistSessionCookies { get; set; }
        public uint BackgroundColor { get; set; }
    }
}
