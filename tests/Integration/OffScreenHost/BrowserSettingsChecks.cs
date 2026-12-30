using System;
using System.Collections.Generic;
using System.Linq;

namespace OffScreenHost
{
    internal static class BrowserSettingsChecks
    {
        internal static void Run()
        {
            const string key = "disable-features";
            const string features = "AutofillAiWalletPrivatePasses,AutofillAmbientAutofill";
            var switches = new Dictionary<string, string> { ["other"] = "value" };
            WindowsTestBrowserSettings.Apply(switches);
            var backend = WindowsTestBrowserSettings.BackendSwitches;
            if (!OperatingSystem.IsWindows())
            {
                if (switches.Count != 1 || backend != null) { throw new InvalidOperationException("Unexpected Windows switches."); }
                return;
            }
            if (switches[key] != features || backend?[key] != features || switches["other"] != "value")
            {
                throw new InvalidOperationException("Incorrect Windows browser switches.");
            }
            switches[key] = "Existing,AutofillAiWalletPrivatePasses";
            WindowsTestBrowserSettings.Apply(switches);
            WindowsTestBrowserSettings.Apply(switches);
            if (switches[key] != "Existing," + features) { throw new InvalidOperationException("Feature merge failed."); }

            string[] args = ["--implicit", "--disable-features=Existing", "--user-data-dir=test profile"];
            var configured = WindowsTestBrowserSettings.ImplicitArguments(args);
            if (!configured.SequenceEqual(new[] { args[0], args[2], "--disable-features=Existing," + features }) ||
                !configured.SequenceEqual(WindowsTestBrowserSettings.ImplicitArguments(configured)))
            {
                throw new InvalidOperationException("Implicit browser arguments must stabilize after one launch.");
            }
        }
    }
}
