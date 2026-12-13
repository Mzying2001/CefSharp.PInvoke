#Requires -Version 7.0

[CmdletBinding()]
param([switch] $Refresh)

. "$PSScriptRoot/runtime-inputs.ps1"

if (-not $IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'The WinForms and WPF demos require Windows x64.'
}

$version = Invoke-Dotnet msbuild $runtimeProject -nologo '-getProperty:Version'
$demoRoot = Join-Path $repoRoot 'artifacts/demos'
$props = Join-Path $demoRoot 'Packages.props'
$packageFiles = @(
    foreach ($component in 'Common', 'Runtime', 'WinForms', 'Wpf') {
        "feed/CefSharp.PInvoke.$component.$version.nupkg"
    }
    'feed/system.runtime.interopservices.runtimeinformation.4.3.0.nupkg'
    'NuGet.Config'
)

if (!$Refresh -and (Test-Path -LiteralPath $props -PathType Leaf)) {
    $prepared = [xml](Get-Content -LiteralPath $props -Raw)
    $generation = $prepared.Project.PropertyGroup.DemoPackageGeneration
    if ($generation -match '^[0-9a-f]{32}$') {
        $packageRoot = Join-Path $demoRoot $generation
        $missing = $packageFiles | Where-Object {
            -not (Test-Path -LiteralPath (Join-Path $packageRoot $_) -PathType Leaf)
        }
        if (!$missing) {
            Write-Host "Using demo packages from '$packageRoot/feed'."
            return
        }
    }
}

# Use a new feed and restore cache even when refreshing the same package version.
$generation = [guid]::NewGuid().ToString('N')
$packageRoot = Join-Path $demoRoot $generation
& "$PSScriptRoot/pack.ps1" -Rid win-x64 -Configuration Release -OutputRoot $packageRoot

foreach ($file in $packageFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $file) -PathType Leaf)) {
        throw "Demo packaging did not produce '$file'."
    }
}

$temporary = Join-Path $demoRoot "$generation.props"
@"
<Project>
  <PropertyGroup>
    <DemoPackageGeneration>$generation</DemoPackageGeneration>
  </PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath $temporary -Encoding utf8
[IO.File]::Move($temporary, $props, $true)
