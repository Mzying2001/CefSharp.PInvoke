using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
#if Wpf
using CefSharp.Wpf;
#elif WinForms
using CefSharp.WinForms;
#elif OffScreen
using CefSharp.OffScreen;
#endif

namespace CefSharp.PInvoke.PackageConsumer
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            string library;
            CefSharpSettings.WcfEnabled = false;
            CefSharpSettings.ShutdownOnExit = false;
            using (var settings = new CefSettings())
            {
                var output = Directory.GetParent(Environment.CurrentDirectory).FullName;
                settings.RootCachePath = Path.Combine(output, "profile");
                settings.LogFile = Path.Combine(output, "cef.log");
                if (!Cef.Initialize(settings)) { throw new InvalidOperationException("CEF initialization failed."); }
            }
            try
            {
                library = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                    .Single(module => string.Equals(module.ModuleName, "libcef.dll", StringComparison.OrdinalIgnoreCase)).FileName;
            }
            finally
            {
                Cef.Shutdown();
            }
            var report = new
            {
                library,
                is64BitProcess = Environment.Is64BitProcess,
                getter = Cef.CefSharpVersion,
                control = typeof(ChromiumWebBrowser).FullName,
                assemblies = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => a.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal))
                    .Select(a => new { identity = a.FullName, path = a.Location, sha256 = Hash(a.Location) }).ToArray()
            };
            Console.WriteLine(new JavaScriptSerializer().Serialize(report));
        }

        private static string Hash(string path)
        {
            using (var hash = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
            }
        }
    }
}
