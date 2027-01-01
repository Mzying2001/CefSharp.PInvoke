[CmdletBinding()]
param([Parameter(Mandatory)][string] $Rid, [switch] $Stability, [switch] $StabilityOnly, [switch] $Performance, [string] $PackageFeed, [string] $PackageManifest)

Set-StrictMode -Version Latest
if ($Performance -and !$StabilityOnly) { throw 'Performance requires Stability only.' }
if ($StabilityOnly -and $Stability) { throw 'Select either extended Integration or Stability only.' }
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$commit = git -C $repoRoot rev-parse HEAD
$output = Join-Path $repoRoot "artifacts/$Rid"
$runId = [guid]::NewGuid().ToString('N')
# Leave room for the nested WPF NuGet cache.
if ($Performance) { $runId = $runId.Substring(0, 12) }
$run = Join-Path $output "integration/$runId"
$install = Join-Path $run '应用 发布'
$project = Join-Path $repoRoot 'tests/Integration/BrowserLifecycle'
New-Item -ItemType Directory -Path $install -Force | Out-Null

function Invoke-Checked([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command failed (exit $LASTEXITCODE). Results directory: $run"
    }
}

function Get-Descendants([int] $RootId, [datetime] $Started) {
    $all = @(Get-CimInstance Win32_Process | Where-Object { $_.CreationDate -ge $Started })
    $parents = [System.Collections.Generic.Queue[int]]::new()
    $seen = [System.Collections.Generic.HashSet[int]]::new()
    $parents.Enqueue($RootId)
    $null = $seen.Add($RootId)
    while ($parents.Count -gt 0) {
        $parent = $parents.Dequeue()
        foreach ($child in $all.Where({ $_.ParentProcessId -eq $parent })) {
            if (-not $seen.Add($child.ProcessId)) { continue }
            $parents.Enqueue($child.ProcessId)
            $role = if ($child.CommandLine) {
                [regex]::Match($child.CommandLine, '(?:^|\s)--type=([^\s"]+)').Groups[1].Value
            } else { '' }
            [ordered]@{
                processId = [int]$child.ProcessId
                parentProcessId = [int]$child.ParentProcessId
                executable = $child.ExecutablePath
                role = $role
                created = $child.CreationDate
                exitCode = $null
                exitObservation = $null
            }
        }
    }
}

function Wait-ForFile([string] $Path, [Diagnostics.Process] $Process, [int] $Seconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        if ($Process.HasExited -or $timer.Elapsed.TotalSeconds -ge $Seconds) {
            throw "PID $($Process.Id) did not produce '$Path'."
        }
        Start-Sleep -Milliseconds 100
    }
}

function Write-Trx($Reports, [string] $Path) {
    $ns = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
    $xml = [xml] "<TestRun xmlns='$ns' id='$([guid]::NewGuid())' name='Windows CEF OffScreen' />"
    $root = $xml.DocumentElement
    $results = $root.AppendChild($xml.CreateElement('Results', $ns))
    $definitions = $root.AppendChild($xml.CreateElement('TestDefinitions', $ns))
    $entries = $root.AppendChild($xml.CreateElement('TestEntries', $ns))
    $listId = '19431567-8539-422a-85d7-44ee4e166bda'
    foreach ($report in $Reports) {
        $id = [guid]::NewGuid().ToString()
        $executionId = [guid]::NewGuid().ToString()
        $test = $definitions.AppendChild($xml.CreateElement('UnitTest', $ns))
        $test.SetAttribute('id', $id)
        $test.SetAttribute('name', $report.name)
        $execution = $test.AppendChild($xml.CreateElement('Execution', $ns))
        $execution.SetAttribute('id', $executionId)
        $method = $test.AppendChild($xml.CreateElement('TestMethod', $ns))
        $method.SetAttribute('className', 'BrowserLifecycle')
        $method.SetAttribute('name', $report.name)
        $entry = $entries.AppendChild($xml.CreateElement('TestEntry', $ns))
        $entry.SetAttribute('testId', $id)
        $entry.SetAttribute('executionId', $executionId)
        $entry.SetAttribute('testListId', $listId)
        $result = $results.AppendChild($xml.CreateElement('UnitTestResult', $ns))
        $result.SetAttribute('testId', $id)
        $result.SetAttribute('executionId', $executionId)
        $result.SetAttribute('testListId', $listId)
        $result.SetAttribute('testType', '13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b')
        $result.SetAttribute('testName', $report.name)
        $result.SetAttribute('outcome', $report.outcome)
        $result.SetAttribute('duration', $report.duration)
        if ($report.error) {
            $resultOutput = $result.AppendChild($xml.CreateElement('Output', $ns))
            $errorInfo = $resultOutput.AppendChild($xml.CreateElement('ErrorInfo', $ns))
            $errorInfo.AppendChild($xml.CreateElement('Message', $ns)).InnerText = $report.error
        }
    }
    $summary = $root.AppendChild($xml.CreateElement('ResultSummary', $ns))
    $failed = @($Reports.Where({ $_.outcome -eq 'Failed' })).Count
    $summary.SetAttribute('outcome', $(if ($failed) { 'Failed' } else { 'Completed' }))
    $counters = $summary.AppendChild($xml.CreateElement('Counters', $ns))
    $counters.SetAttribute('total', [string]$Reports.Count)
    $counters.SetAttribute('executed', [string]$Reports.Count)
    $counters.SetAttribute('passed', [string]($Reports.Count - $failed))
    $counters.SetAttribute('failed', [string]$failed)
    $xml.Save($Path)
}

function Invoke-Case([string] $Name, [string] $Url, [string] $Mode = $Name, [int] $Cycles = 3) {
    $directory = Join-Path $run $Name
    New-Item -ItemType Directory -Path $directory | Out-Null
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $children = @()
    $handles = @{}
    $process = $null
    $started = Get-Date
    $checksRenderer = $Mode -in 'dedicated-helper', 'same-entry', 'custom-scheme', 'script-lifecycle'
    $executable = 'BrowserLifecycle.exe'
    $report = [ordered]@{
        name = $Name; mode = $Mode; outcome = 'Failed'; directory = $directory; duration = $null; error = $null
        browserPid = $null; browserExitCode = $null; children = @(); readiness = $null; shutdown = $null
        forcedCleanup = $false; cycles = $null
    }
    try {
        $launchArgs = @($Mode, $Url, ('"{0}"' -f $directory))
        if ($Rid -eq 'win-x86' -and $Mode -eq 'stress') {
            # Avoid retaining a RendererMetrics mapping per process in the 32-bit stress host.
            $launchArgs = @('--headless', '--disable-gpu', '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding', '--') + $launchArgs
        }
        $process = Start-Process -FilePath (Join-Path $install $executable) -WorkingDirectory $install `
            -ArgumentList $launchArgs -NoNewWindow -PassThru `
            -Environment @{ CEF_PINVOKE_TEST_CYCLES = "$Cycles"; CEF_PINVOKE_TEST_SANDBOX = [string][int][bool]$StabilityOnly } `
            -RedirectStandardOutput (Join-Path $directory 'stdout.log') -RedirectStandardError (Join-Path $directory 'stderr.log')
        $report.browserPid = $process.Id
        if ($checksRenderer) {
            $ready = Join-Path $directory 'ready.json'
            Wait-ForFile $ready $process 45
            $report.readiness = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json -AsHashtable
            $children = @(Get-Descendants $process.Id $started)
            $report.children = $children
            $renderer = @($children.Where({ $_.processId -eq $report.readiness.rendererPid -and $_.role -eq 'renderer' }))
            $expected = if ($StabilityOnly -or $Mode -eq 'same-entry') { $executable } else { 'Backend.Subprocess.exe' }
            if ($renderer.Count -ne 1 -or $renderer[0].executable -ne (Join-Path $install $expected)) {
                throw "Renderer PID $($report.readiness.rendererPid) was not observed running '$expected'."
            }
            foreach ($child in $children) {
                $handle = Get-Process -Id $child.processId -ErrorAction SilentlyContinue
                if ($null -ne $handle) {
                    try {
                        $null = $handle.Handle
                        if ([Math]::Abs(($handle.StartTime - $child.created).TotalMilliseconds) -lt 1) {
                            $handles[$child.processId] = $handle
                            continue
                        }
                    }
                    catch {
                        if (-not $handle.HasExited) { throw }
                    }
                    finally {
                        if (-not $handles.ContainsKey($child.processId)) { $handle.Dispose() }
                    }
                }
                if ($child.processId -eq $report.readiness.rendererPid) {
                    throw "Renderer PID $($child.processId) exited before inspection."
                }
                $child.exitObservation = 'exited-before-handle'
            }
            New-Item -ItemType File -Path (Join-Path $directory 'processes-inspected') | Out-Null
        }

        $exitTimeout = if ($Mode -eq 'stress') { 720000 } elseif ($Mode -eq 'repeated') { 180000 } else { 35000 }
        if (-not $process.WaitForExit($exitTimeout)) {
            throw "Browser PID $($process.Id) did not exit."
        }
        $report.browserExitCode = $process.ExitCode
        if ($process.ExitCode -ne 0) {
            throw "Browser PID $($process.Id) exited with $($process.ExitCode). See stderr.log."
        }
        foreach ($child in $children) {
            if (-not $handles.ContainsKey($child.processId)) { continue }
            $handle = $handles[$child.processId]
            if (-not $handle.WaitForExit(5000)) {
                throw "CEF child PID $($child.processId) survived browser shutdown."
            }
            $child.exitCode = $handle.ExitCode
            $child.exitObservation = 'exit-code'
            if ($child.exitCode -ne 0) {
                throw "CEF child PID $($child.processId) exited with $($child.exitCode)."
            }
        }
        $cleanupTimer = [Diagnostics.Stopwatch]::StartNew()
        do {
            $remaining = @(Get-Descendants $process.Id $started)
            if ($remaining.Count -eq 0 -or $cleanupTimer.Elapsed.TotalSeconds -ge 5) { break }
            Start-Sleep -Milliseconds 100
        } while ($true)
        if ($remaining.Count -ne 0) {
            throw "CEF left $($remaining.Count) untracked child processes after browser exit."
        }
        $report.remainingHelpers = $remaining.Count
        if ($checksRenderer) {
            $report.shutdown = Get-Content -LiteralPath (Join-Path $directory 'closed.json') -Raw | ConvertFrom-Json -AsHashtable
        } elseif ($Mode -in 'repeated', 'stress') {
            $report.cycles = Get-Content -LiteralPath (Join-Path $directory 'cycles.json') -Raw | ConvertFrom-Json -AsHashtable
            if (($Mode -eq 'repeated' -and $report.cycles.samples.Count -ne $Cycles) -or
                ($Mode -eq 'stress' -and $report.cycles.durationMs -lt 600000) -or $report.cycles.finalRoots -ne 0 -or
                $report.cycles.shutdownThread -ne $report.cycles.ownerThread -or -not $report.cycles.shutdownTimeout) {
                throw "Invalid $Mode coverage, shutdown thread or callback root count."
            }
        }
        $report.outcome = 'Passed'
    }
    catch {
        $report.error = $_.Exception.Message
        if ($null -ne $process) {
            try {
                $remaining = @(Get-Descendants $process.Id $started)
                ConvertTo-Json -InputObject $remaining -Depth 5 | Set-Content -LiteralPath (Join-Path $directory 'failure-tree.json') -Encoding utf8
                if (-not $process.HasExited) {
                    $report.forcedCleanup = $true
                    $process.Kill($true)
                    $null = $process.WaitForExit(5000)
                }
                foreach ($child in $remaining) {
                    $orphan = Get-Process -Id $child.processId -ErrorAction SilentlyContinue
                    if ($null -eq $orphan) { continue }
                    try {
                        if (-not $orphan.HasExited -and [Math]::Abs(($orphan.StartTime - $child.created).TotalMilliseconds) -lt 1) {
                            $report.forcedCleanup = $true
                            $orphan.Kill($true)
                        }
                    }
                    finally { $orphan.Dispose() }
                }
            }
            catch {
                $report.error += " Cleanup failed. $($_.Exception.Message)"
            }
            if ($process.HasExited) {
                $report.browserExitCode = $process.ExitCode
            }
        }
    }
    finally {
        foreach ($handle in $handles.Values) { $handle.Dispose() }
        if ($null -ne $process) { $process.Dispose() }
        $report.duration = $timer.Elapsed.ToString('c')
    }
    Write-Host "$Name $($report.outcome) $($report.error)"
    return $report
}

Invoke-Checked python @("$repoRoot/tools/AbiProbe/verify.py", $Rid, '--generate-only')
$properties = @('--artifacts-path', (Join-Path $run 'build'), "-p:CefRid=$Rid", "-p:CefBindings=$output/generated")
Invoke-Checked dotnet (@('publish', "$repoRoot/src/Backend.Subprocess", '-c', 'Release', '-o', $install) + $properties)
$managed = if ($StabilityOnly) { Join-Path $install 'managed' } else { $install }
Invoke-Checked dotnet (@('publish', $project, '-c', 'Release', '-o', $managed) + $properties)

$versions = Get-Content -LiteralPath "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$entry = $versions.cef.distributions[$Rid]
$name = $entry.fileName -replace '\.tar\.bz2$', ''
$distribution = Join-Path $repoRoot "artifacts/cef-cache/$($entry.sha256)/$name"
Get-ChildItem -LiteralPath "$distribution/Release" | Where-Object Extension -in '.dll', '.bin', '.json' | Copy-Item -Destination $install
Copy-Item -Path "$distribution/Resources/*" -Destination $install -Recurse

if ($StabilityOnly) {
    Invoke-Checked pwsh @('-NoProfile', '-File', "$repoRoot/packaging/Windows/build-bootstrap.ps1",
        "$run/bootstrap", $distribution, $Rid)
    Copy-Item "$run/bootstrap/Bootstrap.dll" "$install/BrowserLifecycle.dll"
    Copy-Item "$distribution/Release/bootstrapc.exe" "$install/BrowserLifecycle.exe"
    Set-Content "$install/BrowserLifecycle.exe.cef" '.' -Encoding utf8
}

$serverLog = Join-Path $run 'http.log'
$server = Start-Process python -ArgumentList @('-u', '-m', 'http.server', '0', '--bind', '127.0.0.1', '--directory', ('"{0}"' -f (Join-Path $project 'fixture'))) `
    -NoNewWindow -PassThru -RedirectStandardOutput $serverLog -RedirectStandardError (Join-Path $run 'http-requests.log')
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $line = Get-Content -LiteralPath $serverLog -Raw
        $port = if ($line) { [regex]::Match($line, 'port (\d+)').Groups[1].Value } else { '' }
        if ($server.HasExited -or $clock.Elapsed.TotalSeconds -ge 10) {
            throw "Loopback server did not start. See '$serverLog'."
        }
        if (-not $port) { Start-Sleep -Milliseconds 100 }
    } until ($port)
    $url = "http://127.0.0.1:$port/index.html"
    $reports = @(
        if (-not $StabilityOnly) {
            foreach ($mode in 'dedicated-helper', 'same-entry', 'custom-scheme', 'script-lifecycle', 'missing-helper', 'protocol-mismatch') {
                Invoke-Case $mode $url
            }
        }
        if ($StabilityOnly -and !$Performance) {
            # Exercise the same contracts as Integration with the sandboxed native renderer.
            Invoke-Case custom-scheme $url
            Invoke-Case script-lifecycle $url
        }
        Invoke-Case repeated $url -Cycles $(if ($Stability -or $StabilityOnly) { 100 } else { 3 })
        if ($Stability -or $StabilityOnly) {
            foreach ($number in 1..20) {
                Invoke-Case ('cold-{0:00}' -f $number) $url -Mode dedicated-helper
            }
        }
        if ($Performance) { Invoke-Case stress $url }
    )
}
finally {
    if (-not $server.HasExited) {
        $server.Kill()
        $null = $server.WaitForExit(5000)
    }
    $server.Dispose()
}

[ordered]@{
    rid = $Rid
    commit = $commit
    os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
    display = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
    upstreamCommit = $versions.upstreamCommit
    cefVersion = $versions.cef.version
    cefApiHash = $entry.apiHash
    cefArchiveSha256 = $entry.sha256
    cases = $reports
} | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $run 'processes.json') -Encoding utf8
Write-Trx $reports (Join-Path $run 'integration.trx')
Write-Host "Integration results in '$run'."
if (@($reports.Where({ $_.outcome -eq 'Failed' })).Count -ne 0) {
    throw 'Windows CEF integration failed.'
}
if ($Performance) {
    & "$PSScriptRoot/measure-wpf.ps1" -Rid $Rid -OutputRoot "$run/wpf" -PackageFeed $PackageFeed -PackageManifest $PackageManifest
    Invoke-Checked python @('-B', "$repoRoot/tests/Switch/performance.py", $run, $Rid, $commit)
}
