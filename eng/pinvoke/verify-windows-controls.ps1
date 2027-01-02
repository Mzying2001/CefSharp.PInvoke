[CmdletBinding()]
param([Parameter(Mandatory)][string] $Rid, [switch] $Interactive, [string] $PackageFeed, [string] $PackageManifest)

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/../../tests/Contracts/Read-ApiCoverage.ps1"

$run = Join-Path $repoRoot "artifacts/$Rid/controls/$([guid]::NewGuid().ToString('N'))"
$app = Join-Path $run '控件 发布'
$helper = Join-Path $app 'subprocess'
$results = Join-Path $run 'results'
$officialApp = Join-Path $run 'official'
$officialResults = Join-Path $run 'official-results'
New-Item -ItemType Directory -Path $app, $helper, $results, $officialApp, $officialResults -Force | Out-Null
Write-Host "Windows controls results in '$results'."

Initialize-RuntimeInputs
$components = 'Common', 'WinForms', 'Wpf', 'OffScreen'
foreach ($component in $components[1..3]) {
    Export-OfficialFiles "CefSharp.$component.NETCore" @{
        "ref/net6.0-windows7.0/CefSharp.$component.dll" = Join-Path $inputRoot "CefSharp.$component.dll"
    }
}
Initialize-WindowsBindings $Rid
$fixture = Join-Path $repoRoot 'tests/Gui/WindowsControls'
Invoke-Dotnet build $fixture "-p:CefRid=$Rid" -c Release -o $officialApp "-p:CefSharpRuntimeInputs=$inputRoot"
Export-OfficialImplementations $officialApp $components
if (!$PackageFeed) { Copy-Item -Path "$officialApp/*" -Destination $app -Recurse }
Export-OfficialFiles 'CefSharp.Common.NETCore' @{
    "runtimes/$Rid/lib/net6.0/CefSharp.Core.Runtime.dll" = Join-Path $officialApp $runtimeName
    "runtimes/$Rid/lib/net6.0/Ijwhost.dll" = Join-Path $officialApp 'Ijwhost.dll'
    "runtimes/$Rid/native/CefSharp.BrowserSubprocess.runtimeconfig.json" = Join-Path $officialApp 'CefSharp.BrowserSubprocess.runtimeconfig.json'
    "runtimes/$Rid/native/CefSharp.BrowserSubprocess.dll" = Join-Path $officialApp 'CefSharp.BrowserSubprocess.dll'
    "runtimes/$Rid/native/CefSharp.BrowserSubprocess.exe" = Join-Path $officialApp 'CefSharp.BrowserSubprocess.exe'
    "runtimes/$Rid/native/CefSharp.BrowserSubprocess.Core.dll" = Join-Path $officialApp 'CefSharp.BrowserSubprocess.Core.dll'
}
$targets = @($officialApp)
if ($PackageFeed) {
    . "$PSScriptRoot/windows-feed.ps1"
    $version = (Read-WindowsFeed $PackageFeed $PackageManifest $Rid).packageVersion
    $PackageFeed = (Resolve-Path $PackageFeed).Path
    Invoke-Dotnet publish $fixture "-p:CefRid=$Rid" -c Release -r $Rid -o $app --artifacts-path "$run/consumer" `
        --source $PackageFeed "-p:RestorePackagesPath=$run/packages" "-p:ControlPackageVersion=$version" `
        "-p:CefSharpRuntimeInputs=$inputRoot" '-p:NuGetAudit=false'
    $expected = Join-Path $app 'WindowsControls.exe'
}
else {
    $runtimeProperties = Get-RuntimeBuildProperties (Join-Path $run 'runtime-build') $Rid
    $bindings = Join-Path $repoRoot "artifacts/$Rid/generated"
    if ($env:CefControlRuntime) {
        Copy-Item -LiteralPath (Join-Path $env:CefControlRuntime $runtimeName) -Destination $app
        Copy-Item -LiteralPath "$env:CefControlRuntime/CefSharp.BrowserSubprocess.Core.dll" -Destination $app
        Copy-Item -Path "$env:CefControlRuntime/Backend.*.dll" -Destination $app
    }
    else {
        Invoke-Dotnet build (Join-Path $repoRoot 'src/Backend.SelfHost') -c Release -o $app @runtimeProperties
    }
    Invoke-Dotnet publish (Join-Path $repoRoot 'src/Backend.Subprocess') -c Release -o $helper --artifacts-path (Join-Path $run 'subprocess-build') "-p:CefRid=$Rid" "-p:CefBindings=$bindings"
    $targets += $app, $helper
    $expected = Join-Path $helper 'Backend.Subprocess.exe'
}

$managed = if ($PackageFeed) { Join-Path $app 'managed' } else { $app }
Assert-RuntimeIdentity (Join-Path $managed $runtimeName)
foreach ($component in $components) {
    foreach ($asset in Get-OfficialImplementations $component) {
        Assert-FileHash (Join-Path $managed $asset.Name) $asset.Hash
    }
}
$entry = $versions.cef.distributions[$Rid]
$distribution = Join-Path $repoRoot "artifacts/cef-cache/$($entry.sha256)/$($entry.fileName -replace '\.tar\.bz2$', '')"
foreach ($target in $targets) {
    Get-ChildItem -LiteralPath "$distribution/Release" | Where-Object Extension -in '.dll', '.bin', '.json' | Copy-Item -Destination $target
    Copy-Item -Path "$distribution/Resources/*" -Destination $target -Recurse
}

$publicData = Join-Path $repoRoot 'tests/Contracts/PublicData'
Invoke-Dotnet run --project $publicData -c Release -r $Rid -- --managed $officialApp "$officialResults/managed.json"
Invoke-Dotnet run --project $publicData -c Release -r $Rid --no-build -- --managed $managed "$results/managed.json"
foreach ($record in 'managed.json', 'models.json', 'domains.json') {
    Assert-FileHash "$results/$record" (Get-FileHash -LiteralPath "$officialResults/$record").Hash
}

function Wait-ForResult([string] $Path, [Diagnostics.Process] $Process, [int] $Seconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $Path)) {
        if ($Process.HasExited -or $timer.Elapsed.TotalSeconds -ge $Seconds) {
            throw "PID $($Process.Id) did not write '$Path'."
        }
        Start-Sleep -Milliseconds 100
    }
}

function Get-ControlContractJson($Record, [string] $Field) {
    $value = $Record[$Field]
    if ($Field -in 'binding', 'otherBinding') {
        # The .NET reflection interpreter can add this frame before the invoker is compiled.
        # Keep both original stack traces in the evidence and compare all application frames.
        $value = $value.Clone()
        $frame = '   at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)'
        $value.error = $value.error.Replace("$frame`r`n", '').Replace("$frame`n", '')
    }
    return ($value | ConvertTo-Json -Depth 5 -Compress)
}

function Wait-ControlChildren([Diagnostics.Process] $Owner, [datetime] $Started, [string] $OutputDirectory) {
    # A process created after the owner exited cannot be its child, even if the PID was reused.
    $exited = $Owner.ExitTime
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $remaining = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($Owner.Id)" |
            Where-Object { $_.CreationDate -ge $Started -and $_.CreationDate -le $exited })
        if ($Rid -eq 'win-x86') {
            # Both fixtures can share the OS print bridge after the WOW64 print dialog closes.
            $bridge = Join-Path $env:windir 'splwow64.exe'
            $printing = @($remaining | Where-Object ExecutablePath -eq $bridge)
            if ($printing.Count) {
                $printing | Select-Object ProcessId, ParentProcessId, ExecutablePath, CreationDate |
                    ConvertTo-Json -AsArray | Set-Content "$OutputDirectory/windows-print-bridge.json" -Encoding utf8
                $remaining = @($remaining | Where-Object ExecutablePath -ne $bridge)
            }
        }
        if (!$remaining.Count) { return $remaining.Count }
        $remaining | Select-Object ProcessId, ParentProcessId, ExecutablePath, CommandLine, CreationDate |
            ConvertTo-Json -AsArray | Set-Content "$OutputDirectory/shutdown-children.json" -Encoding utf8
        Start-Sleep -Milliseconds 100
    } while ($deadline.Elapsed.TotalSeconds -lt 5)
    throw "The controls fixture left child processes running. See $OutputDirectory/shutdown-children.json."
}

$pages = Join-Path $repoRoot 'tests/Integration/BrowserLifecycle/fixture'
$serverLog = Join-Path $results 'http.log'
$serverArguments = @('-u', ('"{0}"' -f (Join-Path (Split-Path $pages) 'fixture_server.py')), ('"{0}"' -f $pages))
$server = Start-Process python -ArgumentList $serverArguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $serverLog -RedirectStandardError (Join-Path $results 'http-errors.log')
$browser = $null
$renderer = $null
$officialBrowser = $null
try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $port = [regex]::Match((Get-Content -LiteralPath $serverLog -Raw) ?? '', 'port (\d+)').Groups[1].Value
        if ($server.HasExited -or $timer.Elapsed.TotalSeconds -ge 10) { throw 'The loopback server did not start.' }
        if (-not $port) { Start-Sleep -Milliseconds 100 }
    } until ($port)

    foreach ($target in @($officialApp, $app)) {
        $provider = if ($target -eq $officialApp) { 'official' } else { 'replacement' }
        if (!$PackageFeed) {
            $rendererOutput = Join-Path $run "renderer-$provider"
            New-Item -ItemType Directory -Path $rendererOutput | Out-Null
            $rendererArguments = @("http://127.0.0.1:$port/index.html", ('"{0}"' -f $rendererOutput),
                $(if ($provider -eq 'official') { 'official-javascript' } else { 'replacement' }), '--renderer-probe')
            $probe = Start-Process (Join-Path $target 'WindowsControls.exe') -WorkingDirectory $target -WindowStyle Hidden -ArgumentList $rendererArguments -PassThru
            try {
                if (!$probe.WaitForExit(45000) -or $probe.ExitCode -ne 0) { throw "Renderer probe failed in '$rendererOutput'." }
            }
            finally { if (!$probe.HasExited) { $probe.Kill($true) } }
        }
        # The official Runtime pumps after RunMessageLoop returns and hits a native breakpoint on shutdown.
        $modes = if ($provider -eq 'official') { @('external') } else { @('native', 'external') }
        foreach ($mode in $modes) {
            $loopOutput = Join-Path $run "loop-$provider-$mode"
            New-Item -ItemType Directory -Path $loopOutput | Out-Null
            $loopArguments = @('loop', $mode, $provider, ('"{0}"' -f $loopOutput))
            $probe = Start-Process (Join-Path $target 'WindowsControls.exe') -WorkingDirectory $target -WindowStyle Hidden -ArgumentList $loopArguments -PassThru
            try {
                if (!$probe.WaitForExit(45000) -or $probe.ExitCode -ne 0) { throw "Message loop probe failed in '$loopOutput'." }
            }
            finally { if (!$probe.HasExited) { $probe.Kill($true) } }
        }
        $cookieOutput = Join-Path $run ("cookie-restart-" + (Split-Path $target -Leaf))
        New-Item -ItemType Directory -Path $cookieOutput | Out-Null
        foreach ($mode in '--cookie-write', '--cookie-read') {
            $cookieArguments = @("http://127.0.0.1:$port/index.html", ('"{0}"' -f $cookieOutput))
            if ($target -eq $officialApp) { $cookieArguments += 'official-javascript' }
            $cookieArguments += $mode
            $probe = Start-Process (Join-Path $target 'WindowsControls.exe') -WorkingDirectory $target -WindowStyle Hidden -ArgumentList $cookieArguments -PassThru
            try {
                if (!$probe.WaitForExit(30000) -or $probe.ExitCode -ne 0) { throw "Cookie probe $mode failed in '$cookieOutput'." }
                Copy-Item "$cookieOutput/browser.json" "$cookieOutput/$mode.json"
            }
            finally { if (!$probe.HasExited) { $probe.Kill($true) } }
        }
    }

    $officialArguments = @("http://127.0.0.1:$port/index.html", ('"{0}"' -f $officialResults), 'official-javascript')
    if ($Interactive) {
        $officialArguments += 'interactive'
        Write-Host 'Review official WPF and WinForms, then replacement WPF and WinForms. Drag each window, compose 测试 and press Enter.'
    }
    $officialBrowser = Start-Process (Join-Path $officialApp 'WindowsControls.exe') -WorkingDirectory $officialApp -ArgumentList $officialArguments -PassThru
    $officialStarted = $officialBrowser.StartTime
    if (-not $officialBrowser.WaitForExit($(if ($Interactive) { 360000 } else { 180000 })) -or $officialBrowser.ExitCode -ne 0) {
        throw "The official JavaScript fixture failed. See '$officialResults'."
    }
    $officialJavascript = Get-Content -LiteralPath "$officialResults/browser.json" -Raw | ConvertFrom-Json -AsHashtable

    $browserArguments = @("http://127.0.0.1:$port/index.html", ('"{0}"' -f $results))
    if ($Interactive) { $browserArguments += 'interactive' }
    $browser = Start-Process (Join-Path $app 'WindowsControls.exe') -WorkingDirectory $app -ArgumentList $browserArguments -PassThru
    $browserStarted = $browser.StartTime
    Wait-ForResult (Join-Path $results 'ready.json') $browser $(if ($Interactive) { 360 } else { 180 })
    $ready = Get-Content -LiteralPath "$results/ready.json" -Raw | ConvertFrom-Json -AsHashtable
    $trace = Get-Content -LiteralPath "$results/runtime.log" -Raw
    $rendererMatch = [regex]::Match($trace, "CEF renderer (\d+) for browser $($ready.browserId)\.")
    if (-not $rendererMatch.Success) { throw 'The Runtime did not receive a renderer handshake.' }
    $rendererId = [int]$rendererMatch.Groups[1].Value
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($browser.Id)" |
        Select-Object ProcessId, ParentProcessId, ExecutablePath, CommandLine)
    $children | ConvertTo-Json -AsArray | Set-Content -LiteralPath "$results/children.json" -Encoding utf8
    $observed = $children | Where-Object { $_.ProcessId -eq $rendererId -and $_.ExecutablePath -eq $expected -and $_.CommandLine -match '--type=renderer' }
    if (-not $observed) { throw "The handshake did not identify '$expected' as the renderer." }
    $renderer = Get-Process -Id $rendererId
    $null = $renderer.Handle

    if ($ready.runtime.Location -ne (Join-Path $managed $runtimeName)) { throw 'An unexpected Runtime was loaded.' }
    Assert-FileHash $ready.runtime.Location $ready.runtime.sha256
    New-Item -ItemType File -Path (Join-Path $results 'processes-inspected') | Out-Null
    if (-not $browser.WaitForExit(50000)) { throw 'Windows controls timed out after renderer inspection.' }
    if ($browser.ExitCode -ne 0) { throw "Windows controls failed with exit $($browser.ExitCode). See '$results'." }
    if (-not $renderer.WaitForExit(5000) -or $renderer.ExitCode -ne 0) { throw 'The renderer did not shut down cleanly.' }
    $remainingCount = Wait-ControlChildren $browser $browserStarted $results
    $report = Get-Content -LiteralPath "$results/browser.json" -Raw | ConvertFrom-Json -AsHashtable
    $trace = Get-Content -LiteralPath "$results/runtime.log" -Raw
    if ($trace -match 'CEF callback .*Exception') { throw "CEF callback failed. See '$results/runtime.log'." }
    if (-not $report.isShutdown -or $report.shutdownThread -ne $report.ownerThread -or $report.childCloseThread -ne $report.cefUiThread -or
        $trace -notmatch "CEF browser $($report.browserId) closed on native thread $($report.cefUiThread)\." -or
        $trace -notmatch "CEF Shutdown on native thread $($report.ownerThread); callback roots: 0\.") {
        throw 'The WPF close callback, Shutdown thread or callback root count did not match.'
    }
    if ($officialJavascript.exitCode -ne 0 -or !$officialJavascript.isShutdown) {
        throw 'Official Windows controls failed to shut down cleanly.'
    }
    $officialRemainingCount = Wait-ControlChildren $officialBrowser $officialStarted $officialResults
    if ($officialJavascript.sharedTexture -cne $report.sharedTexture) {
        throw "Shared texture delivery differs: official $($officialJavascript.sharedTexture), replacement $($report.sharedTexture)."
    }
    & python -B "$PSScriptRoot/shared_offscreen.py" windows $Rid $officialResults $results $officialApp $managed
    if ($LASTEXITCODE -ne 0) { throw "Shared OffScreen comparison failed in '$run'." }
    $baseline = "contracts/$($versions.contractProfile)/official-win-x64.json"
    $official = Get-Content -LiteralPath (Join-Path $repoRoot $baseline) -Raw | ConvertFrom-Json -AsHashtable
    if ($official.cef.CefCommitHash -cne $entry.commit -or $official.cef.ApiHashPlatform -cne $entry.apiHash -or
        $official.cef.ApiVersion -ne $versions.cef.apiVersion -or
        $report.javascript.Result -cne $official.javascript.Result -or
        $report.javascript.exception -cne $official.javascript.exception) {
        throw 'The JavaScript round trip differs from the frozen official Windows baseline.'
    }
    if (($officialJavascript.promise | ConvertTo-Json -Compress) -cne ($report.promise | ConvertTo-Json -Compress) -or
        $officialJavascript.iframePromise -cne $report.iframePromise) {
        throw 'Promise behavior differs from the official Windows backend.'
    }
    foreach ($field in 'relaunch', 'keyboard', 'binding', 'otherBinding', 'cookies', 'requests', 'resources', 'resourceCloseCancelled',
        'downloads', 'devTools', 'devToolsArguments', 'devToolsScreenshot', 'devToolsNavigation') {
        if ((Get-ControlContractJson $officialJavascript $field) -cne (Get-ControlContractJson $report $field)) {
            throw "The Windows browser contract differs from the official backend ($field)."
        }
    }
    # shared_offscreen.py already compared WPF and WinForms contracts with spelling outcomes recorded separately.
    $officialChecks = $officialJavascript.gui.checks.Clone()
    $replacementChecks = $report.gui.checks.Clone()
    $officialChecks.Remove('formsContracts')
    $replacementChecks.Remove('formsContracts')
    if (($officialChecks | ConvertTo-Json -Depth 6 -Compress) -cne ($replacementChecks | ConvertTo-Json -Depth 6 -Compress)) {
        throw "Control geometry or keyboard input differs. See '$results'."
    }
    if ($Interactive) {
        foreach ($control in 'wpfReview', 'formsReview') {
            $before = $officialJavascript.gui[$control]
            $after = $report.gui[$control]
            if (!$before.composition -or !$after.composition -or $before.text -cne $after.text -or
                $before.initialDpi -ne $after.initialDpi -or $before.finalDpi -ne $after.finalDpi) {
                throw "Interactive input or DPI differs for $control. See '$run'."
            }
        }
    }
    $coverage = Get-ApiCoverage (Join-Path $repoRoot "contracts/$($versions.contractProfile)")
    foreach ($field in $coverage.windows.members.evidence | Sort-Object -Unique) {
        if (!$report.Contains($field) -or !$officialJavascript.Contains($field)) {
            throw "The Windows comparison is missing evidence for '$field'."
        }
    }
    $coverage.windows | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$results/api-coverage.json" -Encoding utf8
    [ordered]@{
        scenario = 'javascript-round-trip'
        commit = (git -C $repoRoot rev-parse HEAD)
        rid = $Rid
        tfm = 'net8.0-windows'
        cefVersion = $versions.cef.version
        officialEvidence = $baseline
        official = $official.javascript
        replacement = $report.javascript
        relaunch = @{ official = $officialJavascript.relaunch; replacement = $report.relaunch }
        javascript = @{ official = $official.javascript; replacement = $report.javascript }
        promise = @{ official = $officialJavascript.promise; replacement = $report.promise; iframe = $report.iframePromise }
        keyboard = @{ official = $officialJavascript.keyboard; replacement = $report.keyboard }
        binding = @{ official = $officialJavascript.binding; replacement = $report.binding; secondBrowser = $report.otherBinding }
        cookies = @{ official = $officialJavascript.cookies; replacement = $report.cookies }
        requests = @{ official = $officialJavascript.requests; replacement = $report.requests }
        resources = @{ official = $officialJavascript.resources; replacement = $report.resources; closeCancelled = $report.resourceCloseCancelled }
        downloads = @{ official = $officialJavascript.downloads; replacement = $report.downloads }
        devTools = @{ official = $officialJavascript.devTools; replacement = $report.devTools; arguments = $report.devToolsArguments; closeSettled = $report.devToolsCloseSettled }
        passed = $true
        devToolsScreenshot = $report.devToolsScreenshot
        devToolsNavigation = $report.devToolsNavigation
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$results/contracts.json" -Encoding utf8
    [ordered]@{
        commit = (git -C $repoRoot rev-parse HEAD)
        upstreamCommit = $versions.upstreamCommit
        rid = $Rid
        os = [Environment]::OSVersion.VersionString
        cefVersion = $versions.cef.version
        apiHash = $entry.apiHash
        renderer = [IO.Path]::GetRelativePath($app, $expected)
        packageVersion = if ($PackageFeed) { $version } else { $null }
        adapters = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
        official = $officialJavascript.gui
        replacement = $report.gui
        keyboard = $report.keyboard
        remainingHelpers = $remainingCount + $officialRemainingCount
        exitCode = $browser.ExitCode
        forcedCleanup = $false
        interactive = [bool]$Interactive
        desktopReview = 'pending'
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$results/gui.json" -Encoding utf8
    Write-Host "GUI evidence in '$results/gui.json'."
    if (!$PackageFeed -and !$Interactive) {
        $archives = Join-Path $repoRoot 'artifacts/official-inputs'
        New-Item -ItemType Directory -Force -Path $archives | Out-Null
        foreach ($package in $versions.packages) {
            if ($package.id -like 'chromiumembeddedframework.runtime.win-*' -and $package.id -ne "chromiumembeddedframework.runtime.$Rid") { continue }
            $null = Get-OfficialPackage $package.id $archives
        }
        & "$PSScriptRoot/run-official.ps1" -Rid $Rid -Mode Smoke -OutputRoot "$run/hosts" -ReplacementDirectory $app -NuGetSource $archives
    }
    Write-Host 'Windows controls and official JavaScript, network, download and DevTools comparisons passed.'
}
finally {
    foreach ($item in @(@($officialBrowser, $officialResults), @($browser, $results))) {
        $process = $item[0]
        if ($null -ne $process -and !$process.HasExited) {
            $process.Threads | Select-Object Id, ThreadState, WaitReason, TotalProcessorTime |
                ConvertTo-Json -AsArray | Set-Content -LiteralPath "$($item[1])/failure-threads.json" -Encoding utf8
            Get-CimInstance Win32_Process -Filter "ProcessId=$($process.Id) OR ParentProcessId=$($process.Id)" |
                Select-Object ProcessId, ParentProcessId, ExecutablePath, CommandLine |
                ConvertTo-Json -AsArray | Set-Content -LiteralPath "$($item[1])/failure-tree.json" -Encoding utf8
        }
    }
    foreach ($process in $renderer, $browser, $officialBrowser, $server) {
        if ($null -ne $process) {
            if (-not $process.HasExited) { $process.Kill($true) }
            $process.Dispose()
        }
    }
}
