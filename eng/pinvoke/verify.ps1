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
        & "$PSScriptRoot/verify-windows-controls.ps1" -Interactive:$Interactive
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
    $options = @()
    if ($PackagingSmoke) { $options += '--smoke' }
    & python3 -B "$PSScriptRoot/verify_portable_package.py" $Rid @options
    if ($LASTEXITCODE -ne 0) { throw "Portable package verification failed for $Rid." }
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
    & "$PSScriptRoot/verify-integration.ps1" -Stability:$Stability -StabilityOnly:($Suite -eq 'Stability') -Performance:$Performance
    return
}

if (-not $IsWindows -or $Rid -ne 'win-x64') {
    throw "$Rid $Suite requires Windows and the .NET Framework 4.6.2 Developer Pack."
}

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/binding-probe.ps1"
. "$PSScriptRoot/../../tests/Contracts/Read-ApiCoverage.ps1"

if ($Suite -eq 'Switch') {
    if ($Control) { & "$PSScriptRoot/verify-switch.ps1" -Control $Control }
    else { & "$PSScriptRoot/verify-switch.ps1" }
    return
}

if ($Suite -eq 'Packaging') {
    & "$PSScriptRoot/verify-windows-package.ps1" -Rid $Rid -Smoke:$PackagingSmoke
    return
}

if ($Suite -eq 'WindowsControls') {
    & "$PSScriptRoot/verify-windows-controls.ps1"
    return
}

Initialize-RuntimeInputs
$coverage = Get-ApiCoverage (Join-Path $repoRoot "contracts/$($versions.contractProfile)")

$run = Join-Path $runtimeArtifacts "$Rid/contracts/$([guid]::NewGuid().ToString('N'))"
$test = Join-Path $run 'test-runtime'
$missing = Join-Path $run 'missing-runtime'
$production = Join-Path $run 'production-runtime'
$testProject = Join-Path $repoRoot 'tests/Contracts/TestRuntime/TestRuntime.csproj'
$probeProject = Join-Path $repoRoot 'tests/Contracts/BindingProbe/BindingProbe.csproj'
$probe = 'BindingProbe.exe'
Invoke-Dotnet build $testProject -c Release -o $test
Invoke-Dotnet build $probeProject -c Release -o $test "-p:CefSharpRuntimeInputs=$inputRoot"
$testRuntime = Join-Path $test $runtimeName
Assert-RuntimeIdentity $testRuntime

$officialWpf = Join-Path $test 'CefSharp.Wpf.dll'
Export-OfficialImplementations $test @('Common', 'Wpf', 'WinForms', 'OffScreen')
$sets = @(Get-RuntimeReferenceSets)
ConvertTo-Json -InputObject $sets -Depth 5 | Set-Content -LiteralPath "$test/references.json" -Encoding utf8

New-Item -ItemType Directory -Path $missing | Out-Null
$common = $versions.packages | Where-Object id -eq 'CefSharp.Common.NETCore'
$wpf = $versions.packages | Where-Object id -eq 'CefSharp.Wpf.NETCore'
foreach ($file in $probe, 'CefSharp.dll', 'CefSharp.Core.dll') {
    Copy-Item -LiteralPath (Join-Path $test $file) -Destination $missing
}

$positive = Invoke-BindingProbe $test $probe 'dispatch'
if ($positive.exitCode -ne 0 -or -not $positive.is64BitProcess -or
    $positive.getter -cne 'binding-test-runtime' -or $positive.handler.Calls -ne 1 -or
    $positive.handler.Marker -cne 'binding-test-runtime') {
    throw "Runtime dispatch failed. See $test/dispatch.json."
}
$consumerSha256 = (Get-FileHash -LiteralPath (Join-Path $test $probe)).Hash
if ($positive.consumer.sha256 -ne $consumerSha256) {
    throw 'The dispatch probe loaded an unexpected consumer binary.'
}
Assert-ProbeAssembly $positive $testRuntime (Get-FileHash -LiteralPath $testRuntime).Hash
Assert-ProbeAssembly $positive (Join-Path $test 'CefSharp.dll') $common.winX64Assets['runtimes/win-x64/lib/net6.0/CefSharp.dll']
Assert-ProbeAssembly $positive (Join-Path $test 'CefSharp.Core.dll') $common.winX64Assets['runtimes/win-x64/lib/net6.0/CefSharp.Core.dll']
Assert-ProbeAssembly $positive $officialWpf $wpf.winX64Assets['lib/net6.0-windows7.0/CefSharp.Wpf.dll']

$negative = Invoke-BindingProbe $missing $probe 'getter'
if ($negative.exitCode -eq 0 -or $negative.error -ne 'System.IO.FileNotFoundException' -or
    $negative.message -notlike '*CefSharp.Core.Runtime*' -or $negative.consumer.sha256 -ne $consumerSha256 -or
    @($negative.assemblies | Where-Object identity -like 'CefSharp.Core.Runtime,*').Count -ne 0) {
    throw "Expected the same consumer to fail to load the missing Runtime. See $missing/getter.json."
}

$all = @($positive.references | ForEach-Object { $_.references })
$resolved = @($all | Where-Object target).Count
New-Item -ItemType Directory -Path $production | Out-Null
foreach ($file in $probe, 'references.json', 'CefSharp.dll', 'CefSharp.Core.dll', 'CefSharp.Wpf.dll', 'CefSharp.WinForms.dll', 'CefSharp.OffScreen.dll') {
    Copy-Item -LiteralPath (Join-Path $test $file) -Destination $production
}
Initialize-WindowsBindings
$properties = Get-RuntimeBuildProperties (Join-Path $run 'production-build')
Invoke-Dotnet build $runtimeProject -c Release -o $production @properties
$productionRuntime = Join-Path $production $runtimeName
Assert-RuntimeIdentity $productionRuntime
$productionReport = Invoke-BindingProbe $production $probe 'resolve'
if ($productionReport.exitCode -ne 0) { throw "Production Runtime reference probe failed. See $production/resolve.json." }
Assert-ProbeAssembly $productionReport $productionRuntime (Get-FileHash -LiteralPath $productionRuntime).Hash
$productionReferences = @($productionReport.references | ForEach-Object { $_.references })
if ($productionReferences.Count -ne $all.Count) { throw 'The production probe did not resolve the expected reference set.' }
$productionResolved = @($productionReferences | Where-Object target).Count
$report = [ordered]@{
    status = 'passed'
    upstreamCommit = $versions.upstreamCommit
    officialVersion = $versions.officialVersion
    rid = $Rid
    framework = 'net462'
    os = [Environment]::OSVersion.VersionString
    dotnetFrameworkRelease = (Get-ItemProperty 'HKLM:/SOFTWARE/Microsoft/NET Framework Setup/NDP/v4/Full').Release
    resolvedReferences = $resolved
    unresolvedReferences = $all.Count - $resolved
    productionResolvedReferences = $productionResolved
    productionUnresolvedReferences = $productionReferences.Count - $productionResolved
    production = $productionReport
    dispatch = $positive
    missingRuntime = $negative
}
$reportPath = Join-Path $run 'runtime-binding.json'
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $reportPath -Encoding utf8
$coverage | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'api-coverage.json') -Encoding utf8
Write-Host "Dispatch and missing Runtime checks passed. Resolved $resolved of $($all.Count) references."
Write-Host "Production Runtime resolves $productionResolved of $($productionReferences.Count) references."
Write-Host $reportPath
