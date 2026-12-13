[CmdletBinding()]
param([string] $ArchiveRoot = (Join-Path $PSScriptRoot '../../artifacts/official-inputs'))

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/binding-probe.ps1"
$profile = Join-Path $repoRoot "contracts/$($versions.contractProfile)"
$tool = Join-Path $repoRoot 'tools/ContractExtractor'
Invoke-Dotnet build "$tool/ContractExtractor.csproj" -c Release
$root = Join-Path $repoRoot "artifacts/official-contracts/$([guid]::NewGuid().ToString('N'))"
foreach ($index in 1, 2) {
    $output = Join-Path $root $index
    Invoke-Dotnet "$tool/bin/Release/net8.0/ContractExtractor.dll" "$PSScriptRoot/versions.lock.json" $ArchiveRoot $output
    Copy-Item "$profile/behavior.json" $output
    & "$PSScriptRoot/write-api-inventory.ps1" $output
    foreach ($name in 'api.json', 'assembly-refs.json', 'api-inventory.json') {
        Assert-FileHash "$output/$name" (Get-FileHash "$profile/$name").Hash
    }
}
$sets = @(Get-RuntimeReferenceSets)
if ($sets.Count -ne 5 -or !($sets | Where-Object { $_.references.Count -gt 0 })) {
    throw 'Missing actual Runtime callers.'
}
Write-Host "Verified two generations against $profile. Reports in $root"
