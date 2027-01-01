[CmdletBinding()]
param(
    [string] $Rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [ValidateSet('Smoke', 'Measure')]
    [string] $Mode = 'Smoke',

    [string] $OutputRoot = (Join-Path $PSScriptRoot '../../artifacts/official-baseline'),

    [ValidateSet('All', 'Wpf', 'WinForms', 'OffScreen')]
    [string] $Control = 'All',

    [string] $PackageRoot,

    [string] $ReplacementDirectory,

    [string] $NuGetSource = 'https://api.nuget.org/v3/index.json'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. "$PSScriptRoot/switch-fixture.ps1"

function Invoke-Fixture([string] $Name, [int] $Iterations, [int] $TimeoutSeconds) {
    $directory = Join-Path $runDirectory $Name
    $result = Invoke-HostFixture $deployment "$projectName.exe" $directory $fixtureLock.helperPath $Iterations $TimeoutSeconds
    if ($result.runtime -ne $fixtureLock.runtime -or !$result.shutdown -or $result.samples.Count -ne $Iterations -or
        $result.helperPath -ne $fixtureLock.helperPath -or
        $result.cef.ApiVersion -ne $versions.cef.apiVersion -or
        $result.cef.ApiHashPlatform -ne $versions.cef.distributions[$Rid].apiHash -or
        $result.cef.CefCommitHash -ne $versions.cef.distributions[$Rid].commit) {
        throw "$Name failed its browser or runtime version checks. See $directory."
    }
    foreach ($expected in $fixtureLock.assemblies) {
        $expected = $expected.Clone()
        foreach ($key in 'FullName', 'path') { $expected[$key] = $expected[$key].Replace('CefSharp.Wpf', "CefSharp.$Control") }
        if (!($result.assemblies | Where-Object { $_.FullName -ceq $expected.FullName -and $_.path -ceq $expected.path })) {
            throw "$Name did not load $($expected.FullName) from $($expected.path)."
        }
    }
    if (@('libcef.dll','CefSharp.Core.Runtime.dll','ijwhost.dll','plugins/FrozenPlugin.dll') | Where-Object { $_ -notin $result.modules }) {
        throw "$Name did not load the deployed libcef.dll."
    }
    Write-Host "Passed $Name ($Iterations browser iterations)"
    return $result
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
    throw 'The official fixture requires an interactive Windows session and 64-bit PowerShell.'
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$switch = Join-Path $repo 'tests/Switch'
$fixtureLock = Get-Content -LiteralPath "$switch/fixture.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$versions = Get-Content -LiteralPath "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
if ($ReplacementDirectory -and $Mode -ne 'Smoke') { throw 'Replacement comparisons require Smoke mode.' }
if ($Mode -eq 'Measure' -and $Control -notin 'All', 'Wpf') { throw 'Measurement requires Wpf.' }
$names = [ordered]@{ Wpf = 'OfficialFixture'; WinForms = 'WinFormsFixture'; OffScreen = 'OffScreenFixture' }
$controls = if ($Mode -eq 'Measure') { 'Wpf' } elseif ($Control -eq 'All') { $names.Keys } else { $Control }
$root = [IO.Path]::GetFullPath((Join-Path $OutputRoot ("{0}-{1}-{2}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $Mode.ToLowerInvariant(), [Guid]::NewGuid().ToString('N').Substring(0, 8))))
$hosts = Get-Content "$switch/hosts.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$inputs = $fixtureLock.files + $hosts.files
function Invoke-OfficialControl([string] $Control) {
    $projectName = $names[$Control]
    $runDirectory = Join-Path $root $Control
    $packages = if ($PackageRoot) { Join-Path $PackageRoot $Control } else { Join-Path $runDirectory 'packages' }
    if (Test-Path $packages) { throw "Expected an unused package directory: $packages" }

    $source = Join-Path $runDirectory 'source'
    $deployment = Join-Path $runDirectory 'deployment'
    New-Item -ItemType Directory -Path $source -Force | Out-Null
    Write-Host "Evidence directory $runDirectory"

    foreach ($file in $inputs.GetEnumerator()) {
        $inputFile = Join-Path $switch $file.Key
        if ((Get-FileHash -LiteralPath $inputFile).Hash -ne $file.Value) {
            throw "Frozen fixture input changed: $($file.Key)"
        }
        $destination = Join-Path $source $file.Key
        New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
        Copy-Item -LiteralPath $inputFile -Destination $destination
    }
    $project = Join-Path $source "$projectName/$projectName.csproj"
    $arch = $Rid.Split('-')[1]
    $target = @("-p:RuntimeIdentifier=$Rid", "-p:Platform=$arch", "-p:PlatformTarget=$arch")
    $modeOption = '--locked-mode'
    if ($Rid -ne 'win-x64') {
        . "$PSScriptRoot/runtime-inputs.ps1"
        $plugin = Get-SwitchPlugin $Rid $runDirectory
        Copy-Item $plugin "$source/OfficialFixture/plugins/FrozenPlugin.dll" -Force
        $modeOption = '--force-evaluate'
    }
    dotnet restore $project $modeOption --packages $packages --source $NuGetSource --no-cache @target
    if ($LASTEXITCODE) { throw "Fixture restore failed ($LASTEXITCODE)." }
    $ids = 'CefSharp.Common.NETCore', "CefSharp.$Control.NETCore", 'chromiumembeddedframework.runtime', "chromiumembeddedframework.runtime.$Rid"
    & "$PSScriptRoot/verify-inputs.ps1" -PackageRoot $packages -PackageId $ids
    dotnet publish $project --no-restore -c Release @target --self-contained false -o $deployment
    if ($LASTEXITCODE) { throw "Fixture publish failed ($LASTEXITCODE)." }
    python -B "$switch/official.py" deployment $runDirectory $Control $Rid
    if ($LASTEXITCODE) { throw 'Official deployment verification failed.' }
    $environment = Get-FixtureEnvironment $versions (Get-FileHash "$deployment/libcef.dll").Hash.ToLowerInvariant()
    if ($environment.dotnetRuntime -ne $fixtureLock.runtime -or $environment.desktopRuntime -ne $fixtureLock.runtime) {
        throw "Use the locked .NET and desktop runtime $($fixtureLock.runtime)."
    }
    $environment.commit = git -C $repo rev-parse HEAD
    $environment.rid = $Rid
    $environment.tfm = $fixtureLock.tfm
    $environment.configuration = 'Release'
    $environment.packageVersion = $versions.officialVersion
    Write-Json (Join-Path $runDirectory 'environment.json') $environment

    if ($Mode -eq 'Smoke') {
        $reference = Invoke-Fixture 'smoke' 1 60
        python -B "$switch/official.py" smoke $runDirectory $Control $Rid
        if ($LASTEXITCODE) { throw 'Official behavior verification failed.' }
        if ($ReplacementDirectory) {
            # Run the exact published application and BAML against a separate flat application layout.
            $app = Join-Path $runDirectory 'replacement'
            New-Item -ItemType Directory -Path $app | Out-Null
            foreach ($name in "$projectName.exe", "$projectName.dll", "$projectName.runtimeconfig.json", 'Fixture.html', 'plugins') {
                Copy-Item -LiteralPath "$deployment/$name" -Destination $app -Recurse
            }
            foreach ($name in 'CefSharp.dll', 'CefSharp.Core.dll', "CefSharp.$Control.dll") {
                Copy-Item -LiteralPath "$deployment/$name" -Destination $app
            }
            foreach ($pattern in 'Backend.*.dll', 'CefSharp.Core.Runtime.dll', 'subprocess') {
                Copy-Item -Path "$ReplacementDirectory/$pattern" -Destination $app -Recurse
            }
            $helper = 'subprocess/Backend.Subprocess.exe'
            $result = Invoke-HostFixture $app "$projectName.exe" "$runDirectory/comparison" $helper 1 60
            foreach ($field in 'cef', 'javascript', 'plugin', 'screenshot', 'defaults', 'runtime', 'assemblies') {
                if (($result[$field] | ConvertTo-Json -Depth 8 -Compress) -cne ($reference[$field] | ConvertTo-Json -Depth 8 -Compress)) {
                    throw "$Control changed $field. See $runDirectory."
                }
            }
            if (($result.samples[0].Events -join ',') -cne ($reference.samples[0].Events -join ',') -or
                'subprocess/libcef.dll' -notin $result.modules -or 'CefSharp.Core.Runtime.dll' -notin $result.modules -or
                'ijwhost.dll' -in $result.modules -or 'plugins/FrozenPlugin.dll' -notin $result.modules) {
                throw "$Control changed browser events or loaded unexpected modules. See $runDirectory."
            }
            $files = foreach ($file in $result.assemblies.path + @("$projectName.dll", $helper, 'subprocess/libcef.dll')) {
                [ordered]@{ path = $file; sha256 = (Get-FileHash -LiteralPath "$app/$file").Hash }
            }
            Write-Json "$runDirectory/comparison/loaded.json" $files
            Write-Host "Passed $Control replacement comparison."
        }
    }
    else {
        $cold = foreach ($iteration in 1..20) {
            $trial = Invoke-Fixture ('cold-{0:d2}' -f $iteration) 1 60
            $trial.samples[0]
        }
        $loop = Invoke-Fixture 'loop' 100 300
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
}

foreach ($name in $controls) { Invoke-OfficialControl $name }
