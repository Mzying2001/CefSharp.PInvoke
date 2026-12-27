using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    // Only source tests opt in. Never disconnect the system audio server or a shared service.
    internal static class AudioDisconnect
    {
        internal static bool Enabled => Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_AUDIO_DISCONNECT") == "1";

        private static async Task<string> QueryAsync(string program, params string[] args)
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var query = Process.Start(info);
            var output = query.StandardOutput.ReadToEndAsync();
            await query.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (query.ExitCode != 0 && !(program == "/usr/bin/pgrep" && query.ExitCode == 1))
                throw new InvalidOperationException("Audio utility lookup failed");
            return (await output).Trim();
        }

        internal static async Task<bool> DisconnectAsync()
        {
            const string role = "--utility-sub-type=audio.mojom.AudioService";
            using var owner = Process.GetCurrentProcess();
            var pid = owner.Id.ToString();
            var started = DateTime.Now;
            string match;
            if (OperatingSystem.IsWindows())
            {
                match = await QueryAsync("pwsh.exe", "-NoProfile", "-Command",
                    $"Get-CimInstance Win32_Process -Filter 'ParentProcessId={pid}' -ErrorAction Stop | " +
                    "Where-Object { $_.Name -in 'CefSharp.BrowserSubprocess.exe','Backend.Subprocess.exe' " +
                    $"-and $_.CommandLine -like '* --type=utility {role} *' }} | Select-Object -ExpandProperty ProcessId");
            }
            else
            {
                match = await QueryAsync("/usr/bin/pgrep", "-P", pid, "-f", " --type=utility .*--utility-sub-type=audio[.]mojom[.]AudioService( |$)");
            }
            if (match.Length == 0) return false;
            // Ambiguous results fail parsing. Pin the process and verify the test deployment before injection.
            using var service = Process.GetProcessById(int.Parse(match));
            _ = service.Handle;
            var path = service.MainModule.FileName;
            var root = AppContext.BaseDirectory;
            if (OperatingSystem.IsMacOS()) root = Path.GetFullPath(Path.Combine(root, "../Frameworks/"));
            if (service.StartTime <= owner.StartTime || service.StartTime > started || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected audio utility location");
            if (!OperatingSystem.IsWindows())
            {
                var command = await QueryAsync("/bin/ps", "-ww", "-p", match, "-o", "ppid=,args=");
                var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.First() != pid || !words.Contains("--type=utility") || !words.Contains(role))
                    throw new InvalidOperationException("Unexpected audio utility process");
            }
            service.Kill();
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        }
    }
}
