[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Rid,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

. "$PSScriptRoot/target.ps1"
Assert-CefTarget $Rid

$python = if ($IsWindows) { 'python' } else { 'python3' }
if ($Rid -eq 'osx-arm64') {
    & $python "$PSScriptRoot/verify_macos_integration.py" --build-only --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "macOS app bundle build failed (exit code $LASTEXITCODE)." }
}
else {
    & $python "$PSScriptRoot/../../tools/AbiProbe/verify.py" $Rid --configuration $Configuration --build-only
    if ($LASTEXITCODE -ne 0) { throw "Backend build failed for $Rid (exit code $LASTEXITCODE)." }
}

if ($Rid -ne 'osx-arm64') {
    $repo = (Resolve-Path "$PSScriptRoot/../..").Path
    $bindings = Join-Path $repo "artifacts/$Rid/generated"
    $helperOutput = Join-Path $repo "artifacts/runtime/$Rid/$Configuration/subprocess"
    & dotnet publish (Join-Path $repo 'src/Backend.Subprocess') -c $Configuration -o $helperOutput --artifacts-path "$helperOutput-build" "-p:CefRid=$Rid" "-p:CefBindings=$bindings"
    if ($LASTEXITCODE -ne 0) {
        throw "Subprocess publish failed for $Rid (exit code $LASTEXITCODE)."
    }
}

. "$PSScriptRoot/runtime-inputs.ps1"

if ($Rid -eq 'osx-arm64') {
    & $python "$repoRoot/tools/AbiProbe/verify.py" $Rid --generate-only
    if ($LASTEXITCODE) { throw "Failed to generate $Rid bindings." }
}
Initialize-RuntimeInputs
$runtimeOutput = Join-Path $runtimeArtifacts "$Rid/$Configuration/runtime"
$properties = Get-RuntimeBuildProperties (Join-Path $runtimeOutput 'build') $Rid
Invoke-Dotnet build $runtimeProject -c $Configuration -o $runtimeOutput @properties
Assert-RuntimeIdentity (Join-Path $runtimeOutput $runtimeName)

$offScreen = Join-Path $runtimeArtifacts "$Rid/$Configuration/offscreen"
Invoke-Dotnet build (Join-Path $repoRoot 'src/CefSharp.OffScreen') -c $Configuration -o $offScreen --artifacts-path (Join-Path $offScreen 'build') "-p:CefSharpRuntimeInputs=$inputRoot"
Invoke-Dotnet build (Join-Path $repoRoot 'src/Backend.SelfHost') -c $Configuration -o $runtimeOutput @properties
