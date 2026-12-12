using System;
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
            var report = new
            {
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
