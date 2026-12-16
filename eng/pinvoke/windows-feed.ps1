function Read-WindowsFeed([string] $Feed, [string] $Manifest) {
    if (!$Feed -or !$Manifest) { throw 'Specify both -PackageFeed and -PackageManifest.' }
    $contract = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json -AsHashtable
    if ($contract.status -ne 'passed' -or $contract.rid -ne 'win-x64' -or
        $contract.profile -ne $versions.contractProfile -or $contract.helperProtocolVersion -ne $versions.helperProtocolVersion) {
        throw "Unexpected package contract $Manifest."
    }
    if ($contract.ContainsKey('rids')) {
        $rids = @('win-x64', 'linux-x64', 'osx-arm64')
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
