#Requires -Version 7.0

[CmdletBinding()]
param(
    [switch] $Refresh,
    [string] $PackageFeed,
    [string] $PackageManifest,
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug'
)

. "$PSScriptRoot/runtime-inputs.ps1"

if (-not $IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'The WinForms and WPF demos require Windows x64.'
}

. "$PSScriptRoot/windows-feed.ps1"
$demoRoot = Join-Path $repoRoot 'artifacts/demos'
$props = Join-Path $demoRoot 'Packages.props'
$productVersion = Get-PInvokeVersion
if (!$Refresh -and !$PackageFeed -and !$PackageManifest -and (Test-Path -LiteralPath $props)) {
    $prepared = [xml](Get-Content -LiteralPath $props -Raw)
    $generation = $prepared.Project.PropertyGroup.DemoPackageGeneration
    if ($generation -match '^[0-9a-f]{32}$' -and
        $prepared.SelectSingleNode('/Project/PropertyGroup/DemoPackageConfiguration/text()')?.Value -eq $Configuration -and
        $prepared.SelectSingleNode('/Project/PropertyGroup/DemoProductVersion/text()')?.Value -eq $productVersion) {
        $packageRoot = Join-Path $demoRoot $generation
        if (Test-Path "$packageRoot/package-contract.json") {
            $contract = Read-WindowsFeed "$packageRoot/feed" "$packageRoot/package-contract.json"
            if ($contract.packageVersion -eq $prepared.Project.PropertyGroup.CefSharpPInvokePackageVersion) {
                Write-Host "Using demo packages from '$packageRoot/feed'."
                return
            }
        }
    }
}
$generation = [guid]::NewGuid().ToString('N')
$packageRoot = Join-Path $demoRoot $generation
if ($PackageFeed -or $PackageManifest) {
    $packageConfiguration = 'External'
    $contract = Read-WindowsFeed $PackageFeed $PackageManifest
    New-Item -ItemType Directory -Path "$packageRoot/feed" | Out-Null
    foreach ($file in $contract.packages.Keys) {
        Copy-Item -LiteralPath (Join-Path $PackageFeed $file) -Destination "$packageRoot/feed"
    }
    Copy-Item -LiteralPath $PackageManifest -Destination "$packageRoot/package-contract.json"
    '<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>' |
        Set-Content -LiteralPath "$packageRoot/NuGet.Config"
} else {
    $packageConfiguration = $Configuration
    & "$PSScriptRoot/pack.ps1" -Rid win-x64 -Configuration $Configuration -OutputRoot $packageRoot
}
$contract = Read-WindowsFeed "$packageRoot/feed" "$packageRoot/package-contract.json"
$temporary = Join-Path $demoRoot "$generation.props"
@"
<Project>
  <PropertyGroup>
    <CefSharpPInvokePackageVersion>$($contract.packageVersion)</CefSharpPInvokePackageVersion>
    <DemoProductVersion>$productVersion</DemoProductVersion>
    <DemoPackageConfiguration>$packageConfiguration</DemoPackageConfiguration>
    <DemoPackageGeneration>$generation</DemoPackageGeneration>
  </PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath $temporary -Encoding utf8
[IO.File]::Move($temporary, $props, $true)
