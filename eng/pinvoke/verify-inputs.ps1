[CmdletBinding(DefaultParameterSetName = 'Installed')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Installed')][string] $PackageRoot,
    [Parameter(Mandatory, ParameterSetName = 'Archives')][string] $ArchiveRoot,
    [string[]] $PackageId,
    [string] $DistributionRoot
)

. "$PSScriptRoot/runtime-inputs.ps1"

if ($ArchiveRoot) {
    New-Item -ItemType Directory -Force -Path $ArchiveRoot | Out-Null
    $null = Get-OfficialSource $ArchiveRoot
}
if (!$PackageId) { $PackageId = $versions.packages.id }
foreach ($id in $PackageId) {
    $package = Get-LockedPackage $id
    if ($ArchiveRoot) {
        $archive = Get-OfficialPackage $id $ArchiveRoot
    }
    else {
        $lower = $id.ToLowerInvariant()
        $directory = Join-Path $PackageRoot "$lower/$($package.version)"
        $archive = Join-Path $directory "$lower.$($package.version).nupkg"
        Assert-FileHash $archive $package.sha256
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($asset in (Get-LockedAssets $package).GetEnumerator()) {
            $entry = $zip.GetEntry($asset.Key)
            if (!$entry) { throw "Missing $($asset.Key) in $id" }
            $stream = $entry.Open()
            try {
                if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $asset.Value) {
                    throw "Invalid $($asset.Key) in $id"
                }
            }
            finally { $stream.Dispose() }
            if (!$ArchiveRoot) { Assert-FileHash (Join-Path $directory $asset.Key) $asset.Value }
        }
    }
    finally { $zip.Dispose() }
    Write-Host "Verified $id $($package.version)"
}
if ($DistributionRoot) {
    foreach ($distribution in $versions.cef.distributions.Values) {
        Assert-FileHash (Join-Path $DistributionRoot $distribution.fileName) $distribution.sha256
    }
}
