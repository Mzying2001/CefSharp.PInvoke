[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageRoot,

    [string] $DistributionRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Sha256([string] $Path, [string] $Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "SHA256 mismatch for $Path"
    }
}

$versions = Get-Content -LiteralPath "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
foreach ($package in $versions.packages) {
    $id = $package.id.ToLowerInvariant()
    $directory = Join-Path $PackageRoot "$id/$($package.version)"
    Assert-Sha256 (Join-Path $directory "$id.$($package.version).nupkg") $package.sha256
    if ($package.Contains('winX64Assets')) {
        foreach ($asset in $package.winX64Assets.GetEnumerator()) {
            Assert-Sha256 (Join-Path $directory $asset.Key) $asset.Value
        }
    }
}

if ($DistributionRoot) {
    foreach ($distribution in $versions.cef.distributions.Values) {
        Assert-Sha256 (Join-Path $DistributionRoot $distribution.fileName) $distribution.sha256
    }
}
