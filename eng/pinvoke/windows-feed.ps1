function Read-WindowsFeed([string] $Feed, [string] $Manifest, [Parameter(Mandatory)][string] $TargetRid) {
    if (!$Feed -or !$Manifest) { throw 'Specify both -PackageFeed and -PackageManifest.' }
    $contract = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json -AsHashtable
    if ($contract.status -ne 'passed' -or $TargetRid -notin $contract.rids -or
        $contract.profile -ne $versions.contractProfile -or $contract.helperProtocolVersion -ne $versions.helperProtocolVersion) {
        throw "Unexpected package contract $Manifest."
    }
    if ($contract.rids.Count) {
        $rids = if ($contract.rids.Count -eq 1) { @($TargetRid) } else { @($versions.cef.distributions.Keys) }
        $components = @('Runtime', 'Common', 'Wpf', 'WinForms', 'OffScreen') + @($rids | ForEach-Object { "Native.$_" })
        $expected = @($components | ForEach-Object { "CefSharp.PInvoke.$_.$($contract.packageVersion).nupkg" })
        if ((Compare-Object $rids $contract.rids -CaseSensitive) -or
            (Compare-Object $expected @($contract.packages.Keys) -CaseSensitive)) {
            throw "Unexpected candidate package identities in $Manifest."
        }
    }
    $files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
    if (!$files.Count -or (Compare-Object @($contract.packages.Keys) $files.Name -CaseSensitive)) {
        throw "Unexpected package set in $Feed."
    }
    foreach ($file in $files) { Assert-FileHash $file.FullName $contract.packages[$file.Name] }
    return $contract
}
