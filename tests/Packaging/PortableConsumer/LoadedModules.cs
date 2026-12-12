using CefSharp.OffScreen;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class LoadedModules
{
    [DllImport("libSystem.B.dylib")]
    private static extern uint _dyld_image_count();

    [DllImport("libSystem.B.dylib")]
    private static extern IntPtr _dyld_get_image_name(uint index);

    private static IEnumerable<string> NativeImages()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                int start = line.IndexOf('/');
                if (start >= 0) { yield return line.Substring(start); }
            }
        }
        else
        {
            uint count = _dyld_image_count();
            for (uint i = 0; i < count; i++)
            {
                yield return Marshal.PtrToStringUTF8(_dyld_get_image_name(i));
            }
        }
    }

    internal static int Probe(string directory)
    {
        using var log = new StringWriter();
        using var listener = new TextWriterTraceListener(log);
        Trace.Listeners.Add(listener);
        try
        {
            return OffScreenHost.Run(Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"), async () =>
            {
                await using var browser = new ChromiumWebBrowser("data:text/html,<title>Probe</title>");
                await browser.InitialLoad;
                if (!log.ToString().Contains("is ready for browser"))
                {
                    throw new InvalidOperationException("Missing renderer handshake.");
                }
            }, headless: true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { Trace.Listeners.Remove(listener); }
    }

    internal static void Record(string directory)
    {
        var images = NativeImages().Where(path => Path.GetFileName(path) is
            "libcef.so" or "Chromium Embedded Framework" or "libBackend.AppKit.dylib").Distinct().ToArray();
        // An empty location is part of the assertion for embedded assemblies.
#pragma warning disable IL3000
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && (a.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal) ||
                a.GetName().Name.StartsWith("Backend.", StringComparison.Ordinal)))
            .Select(a => new { identity = a.FullName, path = a.Location });
        var coreLibrary = typeof(object).Assembly.Location;
#pragma warning restore IL3000
        File.WriteAllText(Path.Combine(directory, "modules.json"), JsonSerializer.Serialize(new { images, assemblies, coreLibrary }));
    }
}
