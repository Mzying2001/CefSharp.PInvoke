[CmdletBinding()]
param(
    [ValidateSet('Smoke', 'Measure')]
    [string] $Mode = 'Smoke',

    [string] $OutputRoot = (Join-Path $PSScriptRoot '../../artifacts/official-baseline'),

    [string] $PackageRoot = $(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }),

    [string] $NuGetSource = 'https://api.nuget.org/v3/index.json'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-Json([string] $Path, $Value) {
    $Value | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $Path -Encoding utf8
}

function Get-HelperProcesses {
    Get-CimInstance Win32_Process -Filter "Name = 'CefSharp.BrowserSubprocess.exe'" |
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

function Invoke-Fixture([string] $Name, [int] $Iterations, [int] $TimeoutSeconds) {
    $directory = Join-Path $runDirectory $Name
    New-Item -ItemType Directory -Path $directory | Out-Null
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Join-Path $deployment 'OfficialFixture.exe'
    $start.WorkingDirectory = $deployment
    $start.ArgumentList.Add($directory)
    $start.ArgumentList.Add([string] $Iterations)
    $app = [Diagnostics.Process]::Start($start)
    $helpers = [ordered]@{}
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        do {
            foreach ($helper in (Get-HelperProcesses)) {
                $role = [regex]::Match($helper.CommandLine, '--type=([^\s"]+)').Groups[1].Value
                $helpers["$($helper.ProcessId)"] = [ordered]@{
                    pid = $helper.ProcessId
                    parentPid = $helper.ParentProcessId
                    role = $role
                    path = $fixtureLock.helperPath
                }
            }
            if ($app.WaitForExit(100)) { break }
            if ($clock.Elapsed.TotalSeconds -gt $TimeoutSeconds) {
                throw "$Name exceeded $TimeoutSeconds seconds. See $directory."
            }
        } while ($true)

        $wait = [Diagnostics.Stopwatch]::StartNew()
        $remaining = @(Get-HelperProcesses)
        while ($remaining.Count -and $wait.Elapsed.TotalSeconds -lt 5) {
            Start-Sleep -Milliseconds 150
            $remaining = @(Get-HelperProcesses)
        }
        $processes = [ordered]@{
            pid = $app.Id
            exitCode = $app.ExitCode
            observedHelpers = @($helpers.Values)
            remainingHelpers = @($remaining | Select-Object ProcessId, ParentProcessId, Name)
        }
        Write-Json (Join-Path $directory 'processes.json') $processes

        if ($app.ExitCode -ne 0 -or $remaining.Count -ne 0 -or
            !($helpers.Values | Where-Object { $_.role -eq 'renderer' })) {
            foreach ($helper in $remaining) {
                Stop-Process -Id $helper.ProcessId -ErrorAction SilentlyContinue
            }
            throw "$Name failed its process checks. See $directory."
        }
        $result = Get-Content -LiteralPath (Join-Path $directory 'browser.json') -Raw | ConvertFrom-Json -AsHashtable
        if (!$result.shutdown -or $result.samples.Count -ne $Iterations -or
            $result.helperPath -ne $fixtureLock.helperPath -or
            $result.cef.ApiVersion -ne $versions.cef.apiVersion -or
            $result.cef.ApiHashPlatform -ne $versions.cef.distributions['win-x64'].apiHash -or
            $result.cef.CefCommitHash -ne $versions.cef.distributions['win-x64'].commit) {
            throw "$Name failed its browser or runtime version checks. See $directory."
        }
        foreach ($expected in $fixtureLock.assemblies) {
            if (!($result.assemblies | Where-Object { $_.FullName -ceq $expected.FullName -and $_.path -ceq $expected.path })) {
                throw "$Name did not load $($expected.FullName) from $($expected.path)."
            }
        }
        if ('CefSharp/libcef.dll' -notin $result.modules) {
            throw "$Name did not load the deployed libcef.dll."
        }
        Write-Host "Passed $Name ($Iterations browser iterations)"
        return $result
    }
    finally {
        try {
            if (!$app.HasExited) {
                try {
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

function Get-Percentile95([double[]] $Numbers) {
    $sorted = $Numbers | Sort-Object
    $sorted[[int][Math]::Ceiling($Numbers.Count * 0.95) - 1]
}

function Get-RssSlope($Samples) {
    $averageIndex = ($Samples.iteration | Measure-Object -Average).Average
    $averageRss = ($Samples.rssBytes | Measure-Object -Average).Average
    $crossProduct = 0.0
    $squaredDistance = 0.0
    foreach ($sample in $Samples) {
        $distance = $sample.iteration - $averageIndex
        $crossProduct += $distance * ($sample.rssBytes - $averageRss)
        $squaredDistance += $distance * $distance
    }
    $crossProduct / $squaredDistance
}

if (!$IsWindows -or ![Environment]::Is64BitProcess -or ![Environment]::UserInteractive) {
    throw 'The official fixture requires an interactive Windows x64 session and 64-bit PowerShell.'
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$switch = Join-Path $repo 'tests/Switch'
$fixtureLock = Get-Content -LiteralPath "$switch/fixture.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$versions = Get-Content -LiteralPath "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$runDirectory = [IO.Path]::GetFullPath((Join-Path $OutputRoot ("{0}-{1}-{2}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $Mode.ToLowerInvariant(), [Guid]::NewGuid().ToString('N').Substring(0, 8))))
$source = Join-Path $runDirectory 'source'
$deployment = Join-Path $runDirectory 'deployment'
$expectedHelper = Join-Path $deployment ($fixtureLock.helperPath -replace '/', '\')
New-Item -ItemType Directory -Path $source -Force | Out-Null
Write-Host "Evidence directory $runDirectory"

foreach ($file in $fixtureLock.files.GetEnumerator()) {
    $inputFile = Join-Path $switch $file.Key
    if ((Get-FileHash -LiteralPath $inputFile).Hash -ne $file.Value) {
        throw "Frozen fixture input changed: $($file.Key)"
    }
    $destination = Join-Path $source $file.Key
    New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
    Copy-Item -LiteralPath $inputFile -Destination $destination
}
$project = Join-Path $source 'OfficialFixture/OfficialFixture.csproj'
dotnet restore $project --locked-mode --packages $PackageRoot --source $NuGetSource -p:Platform=x64
if ($LASTEXITCODE) { throw "Fixture restore failed ($LASTEXITCODE)." }
& "$PSScriptRoot/verify-inputs.ps1" -PackageRoot $PackageRoot
dotnet build $project --no-restore -c Release -p:Platform=x64 -o $deployment
if ($LASTEXITCODE) { throw "Fixture build failed ($LASTEXITCODE)." }
$deployedAssets = [ordered]@{}
foreach ($package in $versions.packages) {
    if (!$package.Contains('winX64Assets')) { continue }
    foreach ($asset in $package.winX64Assets.GetEnumerator()) {
        $relativePath = switch -Regex ($asset.Key) {
            '^lib/net462/' { $asset.Key.Substring('lib/net462/'.Length); break }
            '^CefSharp/x64/' { 'CefSharp/' + $asset.Key.Substring('CefSharp/x64/'.Length); break }
            '^runtimes/win-x64/native/' { 'CefSharp/' + $asset.Key.Substring('runtimes/win-x64/native/'.Length); break }
            '^CEF/win-x64/' { 'CefSharp/' + $asset.Key.Substring('CEF/win-x64/'.Length); break }
        }
        $deployed = Join-Path $deployment $relativePath
        if ((Get-FileHash -LiteralPath $deployed).Hash -ne $asset.Value) {
            throw "Deployed package asset changed: $relativePath"
        }
        $deployedAssets[$relativePath] = @{ package = $package.id; version = $package.version; source = $asset.Key; sha256 = $asset.Value }
    }
}
$plugin = Get-FileHash -LiteralPath (Join-Path $deployment 'plugins/FrozenPlugin.dll')
if ($plugin.Hash -ne $fixtureLock.files['OfficialFixture/plugins/FrozenPlugin.dll']) {
    throw 'Deployed fixture plugin SHA256 changed.'
}
Write-Json (Join-Path $runDirectory 'deployment.json') $deployedAssets

$os = Get-CimInstance Win32_OperatingSystem
$environment = [ordered]@{
    capturedUtc = [DateTime]::UtcNow.ToString('o')
    os = $os.Caption
    build = [Environment]::OSVersion.Version.ToString()
    processor = @((Get-CimInstance Win32_Processor).Name)
    memoryBytes = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
    graphics = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
    sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    dotnetFrameworkRelease = (Get-ItemProperty 'HKLM:/SOFTWARE/Microsoft/NET Framework Setup/NDP/v4/Full').Release
    dotnetSdk = (dotnet --version)
    powershell = $PSVersionTable.PSVersion.ToString()
    cefVersion = $versions.cef.version
    upstreamCommit = $versions.upstreamCommit
    nativeSha256 = $deployedAssets['CefSharp/libcef.dll'].sha256
}
Write-Json (Join-Path $runDirectory 'environment.json') $environment

if ($Mode -eq 'Smoke') {
    $null = Invoke-Fixture 'smoke' 1 60
}
else {
    $cold = foreach ($iteration in 1..20) {
        $trial = Invoke-Fixture ('cold-{0:d2}' -f $iteration) 1 60
        $trial.samples[0]
    }
    $loop = Invoke-Fixture 'loop-100' 100 300
    $samples = $loop.samples
    $warmed = @($samples | Select-Object -Skip 10)
    $count = $warmed.Count
    $stats = [ordered]@{
        coldFirstPaintMsP95 = Get-Percentile95 $cold.FirstPaintMs
        warmFirstPaintMsP95 = Get-Percentile95 $warmed.FirstPaintMs
        warmRssSlopeBytesPerIteration = Get-RssSlope $warmed
        warmCpuMsPerIteration = ($samples[-1].cpuMs - $samples[9].cpuMs) / $count
        warmAllocatedBytesPerIteration = ($samples[-1].allocatedBytes - $samples[9].allocatedBytes) / $count
        warmPeakLiveBrowserWrappers = ($warmed.liveBrowserWrappers | Measure-Object -Maximum).Maximum
    }
    Write-Json (Join-Path $runDirectory 'measurements.json') @{
        cold = @($cold)
        loop = $samples
        warmupIterations = 10
        environment = $environment
        dpi = $loop.dpi
        results = $stats
    }
}
