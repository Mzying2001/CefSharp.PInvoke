function Write-Json([string] $Path, $Value) {
    $Value | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $Path -Encoding utf8
}

function Get-HelperProcesses([string] $ExpectedHelper) {
    $helperName = [IO.Path]::GetFileName($ExpectedHelper)
    Get-CimInstance Win32_Process -Filter "Name = '$helperName'" |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath -eq $expectedHelper }
}

function Get-FixtureProcessTree([int] $RootId) {
    $found = [Collections.Generic.HashSet[int]]::new()
    [void] $found.Add($RootId)
    $all = @(Get-CimInstance Win32_Process)
    do {
        $previousCount = $found.Count
        foreach ($item in $all) {
            if ($found.Contains($item.ParentProcessId)) { [void] $found.Add($item.ProcessId) }
        }
    } while ($found.Count -gt $previousCount)
    $all | Where-Object { $found.Contains($_.ProcessId) } |
        Select-Object ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine
}

function Invoke-HostFixture([string] $Deployment, [string] $Executable, [string] $Directory, [string] $HelperPath,
    [int] $Iterations = 1, [int] $TimeoutSeconds = 60) {
    $expectedHelper = [IO.Path]::GetFullPath((Join-Path $Deployment $HelperPath))
    New-Item -ItemType Directory -Path $directory | Out-Null
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Join-Path $Deployment $Executable
    $start.WorkingDirectory = $deployment
    $start.ArgumentList.Add($directory)
    $start.ArgumentList.Add([string] $Iterations)
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $app = [Diagnostics.Process]::Start($start)
    $helpers = [ordered]@{}
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        do {
            foreach ($helper in (Get-HelperProcesses $expectedHelper)) {
                if ($helper.ProcessId -eq $app.Id) { continue }
                $role = [regex]::Match($helper.CommandLine, '--type=([^\s"]+)').Groups[1].Value
                $helpers["$($helper.ProcessId)"] = [ordered]@{
                    pid = $helper.ProcessId
                    parentPid = $helper.ParentProcessId
                    role = $role
                    path = [IO.Path]::GetRelativePath($Deployment, $helper.ExecutablePath).Replace('\', '/')
                }
            }
            if ($app.WaitForExit(40)) { break }
            if ($clock.Elapsed.TotalSeconds -gt $TimeoutSeconds) {
                throw "$Executable exceeded $TimeoutSeconds seconds. See $directory."
            }
        } while ($true)

        $wait = [Diagnostics.Stopwatch]::StartNew()
        $remaining = @(Get-HelperProcesses $expectedHelper)
        while ($remaining.Count -and $wait.Elapsed.TotalSeconds -lt 5) {
            Start-Sleep -Milliseconds 150
            $remaining = @(Get-HelperProcesses $expectedHelper)
        }
        $processes = [ordered]@{
            pid = $app.Id
            exitCode = $app.ExitCode
            forcedCleanup = $remaining.Count -ne 0
            observedHelpers = @($helpers.Values)
            remainingHelpers = @($remaining | Select-Object ProcessId, ParentProcessId, Name)
        }
        Write-Json (Join-Path $directory 'processes.json') $processes

        if ($app.ExitCode -ne 0 -or $remaining.Count -ne 0 -or
            !($helpers.Values | Where-Object { $_.role -eq 'renderer' -and $_.parentPid -eq $app.Id })) {
            Write-Json (Join-Path $directory 'failure-tree.json') @(Get-FixtureProcessTree $app.Id)
            foreach ($helper in $remaining) {
                Stop-Process -Id $helper.ProcessId -ErrorAction SilentlyContinue
            }
            throw "$Executable failed its process checks. See $directory."
        }
        $result = Get-Content -LiteralPath (Join-Path $directory 'browser.json') -Raw | ConvertFrom-Json -AsHashtable
        if ($result.exitCode -ne 0 -or !$result.shutdown -or $result.samples.Count -ne $Iterations -or
            $result.helperPath -cne $HelperPath -or @($result.samples | Where-Object OpenBrowsersAfterClose -ne 0).Count) {
            throw "Unexpected browser or shutdown result in $directory."
        }
        return $result
    }
    finally {
        try {
            if (!$app.HasExited) {
                try {
                    Write-Json (Join-Path $directory 'processes.json') @{
                        pid = $app.Id; timedOut = $true; forcedCleanup = $true; observedHelpers = @($helpers.Values)
                    }
                    Write-Json (Join-Path $directory 'timeout-tree.json') @(Get-FixtureProcessTree $app.Id)
                }
                finally {
                    $app.Kill($true)
                    $app.WaitForExit()
                }
            }
        }
        finally {
            $app.Dispose()
        }
    }
}

function Get-FixtureEnvironment($Versions, [string] $NativeSha256) {
    $os = Get-CimInstance Win32_OperatingSystem
    $runtimes = dotnet --list-runtimes
    $frameworks = @{}
    foreach ($framework in 'Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App') {
        $patch = $runtimes | ForEach-Object {
            if ($_ -match ('^' + [regex]::Escape($framework) + ' (8\.0\.\d+) ')) { [version]$Matches[1] }
        } | Sort-Object -Descending | Select-Object -First 1
        if (!$patch) { throw "Missing $framework 8.0." }
        $frameworks[$framework] = $patch.ToString()
    }
    [ordered]@{
        capturedUtc = [DateTime]::UtcNow.ToString('o')
        os = $os.Caption
        build = [Environment]::OSVersion.Version.ToString()
        processor = @((Get-CimInstance Win32_Processor).Name)
        memoryBytes = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
        graphics = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
        sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
        dotnetRuntime = $frameworks['Microsoft.NETCore.App']
        desktopRuntime = $frameworks['Microsoft.WindowsDesktop.App']
        dotnetSdk = (dotnet --version)
        powershell = $PSVersionTable.PSVersion.ToString()
        cefVersion = $versions.cef.version
        upstreamCommit = $versions.upstreamCommit
        nativeSha256 = $NativeSha256
    }
}
