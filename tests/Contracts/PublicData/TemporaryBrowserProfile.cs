#if LIVE_PROTOCOL
using System.Diagnostics;

internal static class TemporaryBrowserProfile
{
    internal static string AppTitle(string profile) => "Loopback fixture " + Path.GetFileName(profile);

    // Chromium keeps BrowserMetrics mapped until the process exits, even after Cef.Shutdown.
    internal static int Run(string probe, string output)
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (probe == "--socket-target" && programs.Length == 0)
            throw new DirectoryNotFoundException("Windows Programs folder");
        string folder = Path.Combine(programs, "Chromium Apps");
        bool existed = probe == "--socket-target" && Directory.Exists(folder);
        string profile = Directory.CreateTempSubdirectory("cefsharp-" + probe[2..] + "-").FullName;
        string? shortcut = null;
        try
        {
            if (probe == "--socket-target")
            {
                string path = Path.Combine(folder, AppTitle(profile) + ".lnk");
                if (File.Exists(path)) throw new IOException("Fixture shortcut already exists.");
                shortcut = path;
            }
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(TemporaryBrowserProfile).Assembly.Location);
            start.ArgumentList.Add("--profile-probe");
            start.ArgumentList.Add(probe);
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(profile);
            using var browser = Process.Start(start)!;
            if (!browser.WaitForExit(100_000))
            {
                browser.Kill(entireProcessTree: true);
                browser.WaitForExit();
                throw new TimeoutException(probe);
            }
            return browser.ExitCode;
        }
        finally
        {
            try
            {
                if (shortcut != null && Directory.Exists(folder))
                {
                    File.Delete(shortcut);
                    if (!existed && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
            }
            finally { Directory.Delete(profile, recursive: true); }
        }
    }
}
#endif
