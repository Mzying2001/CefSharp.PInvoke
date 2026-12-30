#nullable disable
using CefSharp;
using CefSharp.OffScreen;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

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

    private sealed class HandshakeListener : TraceListener
    {
        public readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Write(string message) => WriteLine(message);

        public override void WriteLine(string message)
        {
            if (message?.Contains("CEF renderer ") == true && message.Contains(" for browser ")) { Ready.TrySetResult(true); }
            if (message?.Contains("Renderer protocol version mismatch") == true)
            {
                Ready.TrySetException(new InvalidOperationException(message));
            }
        }
    }

    internal static int Probe(string directory)
    {
        using var listener = new HandshakeListener();
        Trace.Listeners.Add(listener);
        try
        {
            using var settings = Settings(directory);
            return CefSharp.PInvoke.Hosting.OffScreenHost.Run(settings, async () =>
            {
                using var browser = new ChromiumWebBrowser("data:text/html,<title>Probe</title>");
                await browser.WaitForInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(10));
                // CEF can report the navigation before the renderer sends its ready message.
                await listener.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            });
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { Trace.Listeners.Remove(listener); }
    }

    internal static CefSettings Settings(string directory)
    {
        var settings = new CefSettings
        {
            RootCachePath = Path.Combine(directory, "profile"),
            LogFile = Path.Combine(directory, "cef.log")
        };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        return settings;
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
            .Select(a => new { identity = a.FullName, path = a.Location, mvid = a.ManifestModule.ModuleVersionId });
        var coreLibrary = typeof(object).Assembly.Location;
#pragma warning restore IL3000
        File.WriteAllText(Path.Combine(directory, "modules.json"), JsonSerializer.Serialize(new { images, assemblies, coreLibrary }));
    }
}
