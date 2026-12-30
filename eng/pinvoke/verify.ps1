[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64')]
    [string] $Rid,

    [Parameter(Mandatory)]
    [ValidateSet('Abi', 'Contracts', 'Integration', 'Stability', 'Packaging', 'WindowsControls', 'Gui', 'Switch')]
    [string] $Suite,

    [ValidateSet('Wpf', 'WinForms', 'OffScreen')]
    [string] $Control,

    [switch] $Interactive,
    [switch] $AutomatedDrag,
    [switch] $ExcludeGui,
    [string] $PackageFeed,
    [string] $PackageManifest,
    [switch] $PackagingSmoke,
    [switch] $Stability,
    [switch] $Performance
)

if ($Performance -and $Suite -ne 'Stability') { throw '-Performance requires -Suite Stability.' }
if ($PackagingSmoke -and $Suite -ne 'Packaging') { throw '-PackagingSmoke requires -Suite Packaging.' }
if ($Stability -and $Suite -ne 'Integration') { throw '-Stability requires -Suite Integration.' }
if ($ExcludeGui -and ($Suite -ne 'Integration' -or $AutomatedDrag -or $Stability)) {
    throw '-ExcludeGui requires basic Integration without -AutomatedDrag or -Stability.'
}
if ($AutomatedDrag -and ($Interactive -or $Rid -ne 'osx-arm64' -or $Suite -notin 'Gui', 'Integration')) {
    throw '-AutomatedDrag requires osx-arm64 Gui or Integration without -Interactive.'
}
if ($Interactive -and $Suite -ne 'Gui') { throw '-Interactive requires -Suite Gui.' }
if ($Suite -eq 'Gui') {
    $ErrorActionPreference = 'Stop'
    if ($IsWindows -and $Rid -eq 'win-x64') {
        & "$PSScriptRoot/verify-windows-controls.ps1" -Interactive:$Interactive -PackageFeed $PackageFeed -PackageManifest $PackageManifest
        return
    }
    if ($IsMacOS -and $Rid -eq 'osx-arm64') {
        $options = @('--gui')
        if ($AutomatedDrag) { $options += '--automated-drag' }
        if ($Interactive) { $options += '--interactive' }
        & python3 "$PSScriptRoot/verify_macos_integration.py" @options
    }
    elseif ($IsLinux -and $Rid -eq 'linux-x64' -and !$Interactive) {
        & python3 "$PSScriptRoot/verify_linux_integration.py" --gui
    }
    else { throw 'GUI checks require a matching host. Interactive mode requires Windows x64 or macOS arm64.' }
    if ($LASTEXITCODE -ne 0) { throw "GUI verification failed for $Rid." }
    return
}

if ($Suite -eq 'Packaging' -and $Rid -ne 'win-x64') {
    if (!$PackageFeed -or !$PackageManifest -or !$env:CefSharedOffScreen) {
        throw 'Specify PackageFeed and PackageManifest and set CefSharedOffScreen to the shared business DLL.'
    }
    $options = @('--feed', $PackageFeed, '--manifest', $PackageManifest, '--business', $env:CefSharedOffScreen)
    if ($PackagingSmoke) { $options += '--smoke' }
    & python3 -B "$PSScriptRoot/verify_offscreen_package.py" $Rid @options
    if ($LASTEXITCODE -ne 0) { throw "OffScreen package verification failed for $Rid." }
    return
}

if ($Suite -eq 'Abi') {
    $python = if ($IsWindows) { 'python' } else { 'python3' }
    & $python "$PSScriptRoot/../../tools/AbiProbe/verify.py" $Rid
    if ($LASTEXITCODE -ne 0) {
        throw "ABI verification failed for $Rid (exit code $LASTEXITCODE)."
    }
    return
}

if ($Suite -in 'Integration', 'Stability') {
    $ErrorActionPreference = 'Stop'
    $arguments = @()
    if ($Suite -eq 'Stability') { $arguments += '--stability-only' }
    if ($Performance) { $arguments += '--performance' }
    if ($ExcludeGui) { $arguments += '--exclude-gui' }
    if ($AutomatedDrag) { $arguments += '--automated-drag' }
    if ($Stability) { $arguments += '--stability' }
    if ($IsMacOS -and $Rid -eq 'osx-arm64') {
        & python3 "$PSScriptRoot/verify_macos_integration.py" @arguments
        if ($LASTEXITCODE -ne 0) { throw "macOS CEF integration failed (exit code $LASTEXITCODE)." }
        return
    }
    if ($IsLinux -and $Rid -eq 'linux-x64') {
        & python3 "$PSScriptRoot/verify_linux_integration.py" @arguments
        if ($LASTEXITCODE -ne 0) { throw "Linux CEF integration failed (exit code $LASTEXITCODE)." }
        return
    }
    if (-not $IsWindows -or $Rid -ne 'win-x64') {
        throw 'The browser lifecycle integration suite requires a matching Windows x64, Linux x64 or macOS arm64 host.'
    }
    & "$PSScriptRoot/verify-integration.ps1" -Stability:$Stability -StabilityOnly:($Suite -eq 'Stability') -Performance:$Performance -PackageFeed $PackageFeed -PackageManifest $PackageManifest
    return
}

if ($Rid -ne [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier -or (!$IsWindows -and $Suite -ne 'Contracts')) {
    throw "Unsupported host for $Rid $Suite."
}

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/binding-probe.ps1"
. "$PSScriptRoot/../../tests/Contracts/Read-ApiCoverage.ps1"

if ($Suite -eq 'Switch') {
    $options = @{ PackageFeed = $PackageFeed; PackageManifest = $PackageManifest }
    if ($Control) { $options.Control = $Control }
    & "$PSScriptRoot/verify-switch.ps1" @options
    return
}

if ($Suite -eq 'Packaging') {
    & "$PSScriptRoot/verify-windows-package.ps1" -Rid $Rid -Smoke:$PackagingSmoke -PackageFeed $PackageFeed -PackageManifest $PackageManifest
    return
}

if ($Suite -eq 'WindowsControls') {
    & "$PSScriptRoot/verify-windows-controls.ps1" -PackageFeed $PackageFeed -PackageManifest $PackageManifest
    return
}

Initialize-RuntimeInputs
$python = if ($IsWindows) { 'python' } else { 'python3' }
& $python -B (Join-Path $repoRoot 'tests/Contracts/test_offscreen_sources.py')
if ($LASTEXITCODE) { throw 'OffScreen source checks failed.' }
$coverage = Get-ApiCoverage (Join-Path $repoRoot "contracts/$($versions.contractProfile)")

$run = Join-Path $runtimeArtifacts "$Rid/contracts/$([guid]::NewGuid().ToString('N'))"
$desktopControl = Join-Path $run 'desktop-control'
$portableControl = Join-Path $run 'control'
New-Item -ItemType Directory -Path $desktopControl -Force | Out-Null
Export-OfficialImplementations $desktopControl @('OffScreen')
Invoke-Dotnet build "$repoRoot/src/CefSharp.OffScreen" -c Release -o $portableControl --artifacts-path "$run/control-build" "-p:CefSharpRuntimeInputs=$inputRoot"
Invoke-Dotnet run --project "$repoRoot/tools/ContractExtractor" -c Release -- --offscreen $desktopControl $portableControl
& $python -B "$repoRoot/tests/Contracts/check_offscreen.py" $desktopControl $portableControl
if ($LASTEXITCODE) { throw "Unexpected OffScreen surface on $Rid. See $run." }

$test = Join-Path $run 'test-runtime'
$missing = Join-Path $run 'missing-runtime'
$production = Join-Path $run 'production-runtime'
$testProject = Join-Path $repoRoot 'tests/Contracts/TestRuntime/TestRuntime.csproj'
$probeProject = Join-Path $repoRoot 'tests/Contracts/BindingProbe/BindingProbe.csproj'
$probe = if ($IsWindows) { 'BindingProbe.exe' } else { 'BindingProbe' }
Invoke-Dotnet build $testProject -c Release -o $test
Invoke-Dotnet build $probeProject "-p:CefRid=$Rid" -c Release -o $test "-p:CefSharpRuntimeInputs=$inputRoot"
$testRuntime = Join-Path $test $runtimeName
Assert-RuntimeIdentity $testRuntime

$officialWpf = Join-Path $test 'CefSharp.Wpf.dll'
$components = if ($IsWindows) { 'Common', 'Wpf', 'WinForms', 'OffScreen' } else { 'Common' }
Export-OfficialImplementations $test $components
$sets = @(Get-RuntimeReferenceSets -CommonOnly:(!$IsWindows))
ConvertTo-Json -InputObject $sets -Depth 5 | Set-Content -LiteralPath "$test/references.json" -Encoding utf8

New-Item -ItemType Directory -Path $missing | Out-Null
$common = $versions.packages | Where-Object id -eq 'CefSharp.Common.NETCore'
$wpf = $versions.packages | Where-Object id -eq 'CefSharp.Wpf.NETCore'
$probeFiles = @($probe, 'BindingProbe.dll', 'BindingProbe.deps.json', 'BindingProbe.runtimeconfig.json')
foreach ($file in $probeFiles + @('CefSharp.dll', 'CefSharp.Core.dll')) {
    Copy-Item -LiteralPath (Join-Path $test $file) -Destination $missing
}

$positive = Invoke-BindingProbe $test $probe 'dispatch'
if ($positive.exitCode -ne 0 -or -not $positive.is64BitProcess -or
    $positive.getter -cne 'binding-test-runtime' -or $positive.handler.Calls -ne 1 -or
    $positive.handler.Marker -cne 'binding-test-runtime') {
    throw "Runtime dispatch failed. See $test/dispatch.json."
}
$consumerSha256 = (Get-FileHash -LiteralPath (Join-Path $test 'BindingProbe.dll')).Hash
if ($positive.consumer.sha256 -ne $consumerSha256) {
    throw 'The dispatch probe loaded an unexpected consumer binary.'
}
Assert-ProbeAssembly $positive $testRuntime (Get-FileHash -LiteralPath $testRuntime).Hash
Assert-ProbeAssembly $positive (Join-Path $test 'CefSharp.dll') $common.winX64Assets['runtimes/win-x64/lib/net6.0/CefSharp.dll']
Assert-ProbeAssembly $positive (Join-Path $test 'CefSharp.Core.dll') $common.winX64Assets['runtimes/win-x64/lib/net6.0/CefSharp.Core.dll']
if ($IsWindows) { Assert-ProbeAssembly $positive $officialWpf $wpf.winX64Assets['lib/net6.0-windows7.0/CefSharp.Wpf.dll'] }

$negative = Invoke-BindingProbe $missing $probe 'getter'
if ($negative.exitCode -eq 0 -or $negative.error -ne 'System.IO.FileNotFoundException' -or
    $negative.message -notlike '*CefSharp.Core.Runtime*' -or $negative.consumer.sha256 -ne $consumerSha256 -or
    @($negative.assemblies | Where-Object identity -like 'CefSharp.Core.Runtime,*').Count -ne 0) {
    throw "Expected the same consumer to fail to load the missing Runtime. See $missing/getter.json."
}

$all = @($positive.references | ForEach-Object { $_.references })
$resolved = @($all | Where-Object target).Count
New-Item -ItemType Directory -Path $production | Out-Null
foreach ($file in $probeFiles + @('references.json')) {
    Copy-Item -LiteralPath (Join-Path $test $file) -Destination $production
}
Export-OfficialImplementations $production $components
$python = if ($IsWindows) { 'python' } else { 'python3' }
& $python "$repoRoot/tools/AbiProbe/verify.py" $Rid --generate-only
if ($LASTEXITCODE) { throw "Binding generation failed for $Rid." }
$properties = Get-RuntimeBuildProperties (Join-Path $run 'production-build') $Rid
Invoke-Dotnet build $runtimeProject -c Release -o $production @properties
$productionRuntime = Join-Path $production $runtimeName
Assert-RuntimeIdentity $productionRuntime
$productionReport = Invoke-BindingProbe $production $probe 'resolve'
if ($productionReport.exitCode -ne 0 -or $productionReport.getter -ne "$($versions.officialVersion).0") { throw "Production Runtime reference probe failed. See $production/resolve.json." }
Assert-ProbeAssembly $productionReport $productionRuntime (Get-FileHash -LiteralPath $productionRuntime).Hash
# Exercise the same consumer without the desktop shared framework or any controls.
$console = Join-Path $run 'console'
New-Item -ItemType Directory -Path $console | Out-Null
foreach ($file in $probeFiles + @('CefSharp.dll', 'CefSharp.Core.dll', $runtimeName)) {
    Copy-Item -LiteralPath (Join-Path $production $file) -Destination $console
}
Copy-Item "$production/Backend.*.dll" -Destination $console
@{ runtimeOptions = @{ tfm = 'net8.0'; framework = @{ name = 'Microsoft.NETCore.App'; version = '8.0.0' } } } |
    ConvertTo-Json -Depth 4 | Set-Content "$console/BindingProbe.runtimeconfig.json" -Encoding utf8
$consoleReport = Invoke-BindingProbe $console $probe 'getter'
if ($consoleReport.exitCode -ne 0 -or $consoleReport.getter -cne $productionReport.getter) {
    throw "Console Runtime load failed. See $console/getter.json."
}
Assert-ProbeAssembly $consoleReport (Join-Path $console $runtimeName) (Get-FileHash $productionRuntime).Hash
$productionReferences = @($productionReport.references | ForEach-Object { $_.references })
if ($productionReferences.Count -ne $all.Count) { throw 'The production probe did not resolve the expected reference set.' }
$profileRoot = Join-Path $repoRoot "contracts/$($versions.contractProfile)"
Assert-RuntimeCoverage $profileRoot $productionReport $Rid
$surface = Join-Path $run 'surface'
New-Item -ItemType Directory -Path $surface | Out-Null
Copy-Item -LiteralPath $productionRuntime -Destination $surface
Invoke-Dotnet run --project "$repoRoot/tools/ContractExtractor" -c Release -- --surface $surface
Invoke-Dotnet run --project "$repoRoot/tools/ContractExtractor" -c Release --no-build -- --runtime-contract "$inputRoot/official-$runtimeName" $productionRuntime "$run/runtime-differences.txt"
if (Compare-Object (Get-Content "$profileRoot/CefSharp.Core.Runtime.txt") (Get-Content "$surface/CefSharp.Core.Runtime.txt") -CaseSensitive) {
    throw "Unexpected Runtime API on $Rid. See $surface."
}
foreach ($component in $components) {
    foreach ($asset in Get-OfficialImplementations $component) {
        Assert-ProbeAssembly $productionReport (Join-Path $production $asset.Name) $asset.Hash
    }
}
$productionResolved = @($productionReferences | Where-Object target).Count
$report = [ordered]@{
    status = 'passed'
    commit = git -C $repoRoot rev-parse HEAD
    configuration = 'Release'
    upstreamCommit = $versions.upstreamCommit
    officialVersion = $versions.officialVersion
    rid = $Rid
    framework = if ($IsWindows) { 'net8.0-windows' } else { 'net8.0' }
    os = [Environment]::OSVersion.VersionString
    runtime = [Runtime.InteropServices.RuntimeInformation]::FrameworkDescription
    resolvedReferences = $resolved
    unresolvedReferences = $all.Count - $resolved
    productionResolvedReferences = $productionResolved
    productionUnresolvedReferences = $productionReferences.Count - $productionResolved
    console = $consoleReport
    production = $productionReport
    dispatch = $positive
    missingRuntime = $negative
}
Invoke-Dotnet run --project "$repoRoot/tools/ContractExtractor" -c Release -- --links $production "$run/member-links.json"
$reportPath = Join-Path $run 'runtime-binding.json'
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $reportPath -Encoding utf8
$coverage | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'api-coverage.json') -Encoding utf8
& $python -B "$repoRoot/tests/Contracts/member_inventory.py" $profileRoot $run
if ($LASTEXITCODE) { throw "Member inventory failed on $Rid." }
& $python -B "$repoRoot/tests/Contracts/runtime_findings.py" $profileRoot $run
if ($LASTEXITCODE) { throw "Runtime findings changed on $Rid." }
if ($IsWindows) {
    $data = New-Item -ItemType Directory -Path "$run/public-data"
    Invoke-Dotnet run --project "$repoRoot/tests/Contracts/PublicData" -c Release -- $production $data.FullName "$profileRoot/api.json"
    # Use a separate process so the runtime-only type load stays independent of Visual Studio.
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $server = & $vswhere -latest -products '*' -find 'Common7/IDE/CommonExtensions/Microsoft/Windows.Forms/DesignToolsServer/Common/Microsoft.DotNet.DesignTools.Server.dll'
        if ($server) {
            Invoke-Dotnet run --project "$repoRoot/tests/Contracts/PublicData" -c Release --no-build -- --designer $production "$data/designer.json" $server
        }
    }
    & $python -B "$repoRoot/tests/Contracts/PublicData/trace.py" $data.FullName $profileRoot
    if ($LASTEXITCODE) { throw "Public data verification failed on $Rid." }
}
Write-Host "Dispatch and missing Runtime checks passed. Resolved $resolved of $($all.Count) references."
Write-Host "Production Runtime resolves $productionResolved of $($productionReferences.Count) references."
Write-Host $reportPath
