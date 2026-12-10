[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64')]
    [string] $Rid,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

. "$PSScriptRoot/runtime-inputs.ps1"

if (-not $IsWindows) {
    throw "$Rid Runtime verification requires Windows and the .NET Framework 4.6.2 Developer Pack."
}

Initialize-RuntimeInputs
$runtimeOutput = Join-Path $runtimeArtifacts "$Rid/$Configuration/runtime"
Invoke-Dotnet build $runtimeProject -c $Configuration -o $runtimeOutput
Assert-RuntimeIdentity (Join-Path $runtimeOutput $runtimeName)
