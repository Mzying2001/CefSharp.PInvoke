[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Executable,
    [ValidateRange(1, 100)][int] $Iterations = 3
)

$ErrorActionPreference = 'Stop'
$path = (Get-Item -LiteralPath $Executable).FullName
if ([IO.Path]::GetFileName($path) -notin 'WinFormsDemo.exe', 'WpfDemo.exe') {
    throw 'Specify the built WinFormsDemo.exe or WpfDemo.exe.'
}

# Process.MainWindowHandle excludes hidden windows. Match the demo title and owning PID.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class DemoWindow
{
    private delegate bool Visit(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visit callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);

    public static bool Find(int pid, bool close)
    {
        bool found = false;
        EnumWindows((window, data) =>
        {
            GetWindowThreadProcessId(window, out int owner);
            if (owner != pid) return true;
            var title = new StringBuilder(128);
            GetWindowText(window, title, title.Capacity);
            if (!title.ToString().StartsWith("CefSharp.PInvoke - ", StringComparison.Ordinal)) return true;
            found = !close || PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
'@

function Start-DemoProcess([string] $Profile) {
    $start = [Diagnostics.ProcessStartInfo]::new($path)
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($path)
    $start.UseShellExecute = $false
    $start.WindowStyle = 'Hidden'
    $start.Environment['CEF_PINVOKE_DEMO_PROFILE_ROOT'] = $Profile
    return [Diagnostics.Process]::Start($start)
}

for ($i = 1; $i -le $Iterations; $i++) {
    $profile = [IO.Directory]::CreateTempSubdirectory('cefsharp-demo-')
    $first = $second = $null
    try {
        $first = Start-DemoProcess $profile.FullName
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            Start-Sleep -Milliseconds 200
            $first.Refresh()
            if ($first.HasExited) { throw "Premature exit $($first.ExitCode)" }
            if ([DateTime]::UtcNow -gt $deadline) { throw 'Demo window did not appear.' }
        } until ([DemoWindow]::Find($first.Id, $false))
        Start-Sleep -Seconds 3
        $renderer = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($first.Id)" |
            Where-Object { $_.CommandLine -match ' --type=renderer ' }
        if (!$renderer) { throw 'No renderer before relaunch.' }
        $second = Start-DemoProcess $profile.FullName
        if (!$second.WaitForExit(20000) -or $second.ExitCode -ne 0 -or $first.HasExited) {
            throw 'Relaunch did not reuse the original instance.'
        }
        if (![DemoWindow]::Find($first.Id, $true) -or !$first.WaitForExit(40000) -or $first.ExitCode -ne 0) {
            throw 'The original instance did not close cleanly.'
        }
        Write-Host "Relaunch and shutdown passed ($i/$Iterations)."
    }
    finally {
        foreach ($process in $second, $first) {
            if ($process) {
                if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
                $process.Dispose()
            }
        }
        $profile.Delete($true)
    }
}
