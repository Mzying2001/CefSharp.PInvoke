[CmdletBinding()]
param(
    [string] $ArchiveRoot = (Join-Path $PSScriptRoot '../../artifacts/official-inputs'),
    [string] $OutputRoot = (Join-Path $PSScriptRoot '../../artifacts/official-assets'),
    [string] $TargetRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [switch] $CommonOnly
)

. "$PSScriptRoot/runtime-inputs.ps1"
if ($CommonOnly -and !$PSBoundParameters.ContainsKey('OutputRoot')) { $OutputRoot = Join-Path $repoRoot 'artifacts/common-assets' }
if (!$IsWindows -and !$CommonOnly) { throw 'Use -CommonOnly on non-Windows hosts.' }
New-Item -ItemType Directory -Force -Path $ArchiveRoot, $OutputRoot | Out-Null
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$assets = foreach ($package in $versions.packages) {
    if ($CommonOnly -and $package.id -ne 'CefSharp.Common.NETCore') { continue }
    $assetsForTarget = Get-LockedAssets $package $(if ($TargetRid.StartsWith('win-')) { $TargetRid } else { 'win-x64' })
    if (!$assetsForTarget.Count) { continue }
    $archive = Get-OfficialPackage $package.id $ArchiveRoot
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($path in ($assetsForTarget.Keys | Sort-Object -CaseSensitive)) {
            if ($CommonOnly -and $path -cnotmatch '^runtimes/win-[^/]+/lib/net6\.0/CefSharp(\.Core)?\.dll$') { continue }
            $tfm = if ($path -match '^(?:ref|(?:runtimes/win-[^/]+/)?lib)/([^/]+)/') { $Matches[1] }
            $role = if ($path.StartsWith('ref/')) { 'reference' }
                elseif ($tfm -and $path -notmatch '/(Ijwhost|CefSharp.Core.Runtime)\.dll$') { 'implementation' }
                else { 'official' }
            $rid = if ($path -match '^(runtimes|CEF)/([^/]+)/') { $Matches[2] }
            $relative = "$($package.id)/$($package.version)/$path"
            if (!$paths.Add($relative)) { throw "Duplicate output: $relative" }
            $destination = Join-Path $OutputRoot $relative
            New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($path), $destination, $true)
            Assert-FileHash $destination $assetsForTarget[$path]
            $identity = if ($path -match '/CefSharp[^/]*\.dll$') {
                [Reflection.AssemblyName]::GetAssemblyName($destination).FullName
            }
            [ordered]@{
                package = $package.id; version = $package.version; tfm = $tfm; rid = $rid
                role = $role; path = $path; file = $relative; sha256 = $assetsForTarget[$path]
                assemblyFullName = $identity
            }
        }
    }
    finally { $zip.Dispose() }
}
if ($CommonOnly -and $assets.Count -ne 2) { throw 'Missing Common implementation.' }
$manifest = [ordered]@{ upstreamCommit = $versions.upstreamCommit; assets = @($assets) }
$manifest | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $OutputRoot 'assets.json') -Encoding utf8
