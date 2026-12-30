using CefSharp.Enums;
using CefSharp.Handler;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace CefSharp.PInvoke.Demos
{
    internal sealed class BrowserApplication : BrowserProcessHandler
    {
        private readonly object gate = new object();
        private Action postActivation;
        private bool activationPending;

        internal bool Initialize(CefSettingsBase settings, string demoName)
        {
            var root = Environment.GetEnvironmentVariable("CEF_PINVOKE_DEMO_PROFILE_ROOT");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CefSharp.PInvoke", "Demos");
            }
            var profile = Path.Combine(root, demoName);
            Directory.CreateDirectory(profile);
            settings.RootCachePath = profile;
            settings.LogFile = Path.Combine(profile, "cef.log");

            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            if (Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: this)) { return true; }

            var code = Cef.GetExitCode();
            if (code == ResultCode.NormalExitProcessNotified) { return false; }
            throw new InvalidOperationException($"CEF initialization failed. Exit code {(int)code} ({code}).");
        }

        // A second launch can arrive before the first window is shown.
        internal void WindowShown(Action activate)
        {
            var ui = SynchronizationContext.Current;
            lock (gate)
            {
                postActivation = () => ui.Post(_ => activate(), null);
                if (activationPending) { postActivation(); }
            }
        }

        protected override bool OnAlreadyRunningAppRelaunch(IReadOnlyDictionary<string, string> commandLine, string currentDirectory)
        {
            lock (gate)
            {
                if (postActivation == null) { activationPending = true; }
                else { postActivation(); }
            }
            return true;
        }

        internal static void Shutdown()
        {
            try
            {
                Cef.WaitForBrowsersToClose(10000);
            }
            finally
            {
                Cef.Shutdown();
            }
        }
    }
}
