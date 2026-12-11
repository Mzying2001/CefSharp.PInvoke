[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64')]
    [string] $Rid,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$python = if ($IsWindows) { 'python' } else { 'python3' }
& $python "$PSScriptRoot/../../tools/AbiProbe/verify.py" $Rid --configuration $Configuration --build-only
if ($LASTEXITCODE -ne 0) {
    throw "Backend build failed for $Rid (exit code $LASTEXITCODE)."
}

if ($Rid -ne 'win-x64') {
    return
}

. "$PSScriptRoot/runtime-inputs.ps1"

Initialize-RuntimeInputs
$runtimeOutput = Join-Path $runtimeArtifacts "$Rid/$Configuration/runtime"
Invoke-Dotnet build $runtimeProject -c $Configuration -o $runtimeOutput
Assert-RuntimeIdentity (Join-Path $runtimeOutput $runtimeName)

$bindings = Join-Path $repoRoot "artifacts/$Rid/generated"
$helperOutput = Join-Path $runtimeArtifacts "$Rid/$Configuration/subprocess"
Invoke-Dotnet publish (Join-Path $repoRoot 'src/Backend.Subprocess') -c $Configuration -o $helperOutput "-p:CefRid=$Rid" "-p:CefBindings=$bindings"
