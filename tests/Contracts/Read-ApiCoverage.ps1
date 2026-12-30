function Get-ApiCoverage([string] $ProfileDirectory) {
    $inventory = Get-Content -Raw -LiteralPath (Join-Path $ProfileDirectory 'api-inventory.json') | ConvertFrom-Json -AsHashtable
    $scope = Get-Content -Raw -LiteralPath (Join-Path $ProfileDirectory 'verified-members.json') | ConvertFrom-Json -AsHashtable
    $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $categories = @{ crossPlatform = 0; windowsOnly = 0; pendingPort = 0 }
    $members = @{}
    foreach ($item in $inventory.entries) {
        $asset = "$($item.package)/$($item.path)"
        if (!$keys.Add("$asset/$($item.token)") -or !$categories.ContainsKey($item.category)) {
            throw "Invalid API inventory record $asset/$($item.token)."
        }
        $categories[$item.category]++
        $name = "$asset/$($item.name)"
        if (!$members.ContainsKey($name)) { $members[$name] = [Collections.Generic.List[hashtable]]::new() }
        $members[$name].Add($item)
        $members["$asset/$($item.token)"] = @($item)
    }

    $assets = @{
        interface = 'CefSharp.Common.NETCore/ref/net6.0/CefSharp.dll'
        facade = 'CefSharp.Common.NETCore/ref/net6.0/CefSharp.Core.dll'
        wpf = 'CefSharp.Wpf.NETCore/ref/net6.0-windows7.0/CefSharp.Wpf.dll'
    }
    $checked = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $windows = foreach ($group in $scope.windows) {
        foreach ($key in $assets.Keys | Sort-Object) {
            if (!$group.Contains($key)) { continue }
            $asset = $assets[$key]
            foreach ($type in $group[$key].Keys) {
                foreach ($member in $group[$key][$type]) {
                    $name = if ($member.StartsWith('0x')) { $member } else { "$($type)::$member" }
                    $matches = @($members["$asset/$name"] | Where-Object { $_.name.StartsWith("$($type)::", [StringComparison]::Ordinal) })
                    if ($matches.Count -ne 1 -or !$checked.Add("$asset/$($matches[0].token)")) {
                        throw "Unknown, ambiguous or duplicate supported API $asset/$name."
                    }
                    [ordered]@{ asset = $asset; token = $matches[0].token; name = $matches[0].name; evidence = $group.evidence }
                }
            }
        }
    }
    $overloads = @{
        'Cef.Initialize' = '0x06000017'
        'WebBrowserExtensions.EvaluateScriptAsync' = '0x060004ad'
        'WebBrowserExtensions.EvaluateScriptAsPromiseAsync' = '0x060004aa'
        'DevToolsClient.ExecuteDevToolsMethodAsync' = '0x060000fd'
    }
    $portable = foreach ($group in $scope.portable) {
        foreach ($member in $group.members) {
            if (!$checked.Add($member)) { throw "Duplicate portable API $member." }
            if ($member -ceq 'OffScreenHost.Run') {
                [ordered]@{ member = $member; evidence = $group.evidence; extension = $true }
                continue
            }
            $type, $method = $member.Split('.')
            $asset = $assets.interface
            if ($type -eq 'ChromiumWebBrowser') {
                $asset = 'CefSharp.OffScreen.NETCore/ref/net6.0-windows7.0/CefSharp.OffScreen.dll'
                $type = "OffScreen.$type"
            }
            if ($type -in 'DevToolsClient', 'Cef') { $asset = $assets.facade }
            if ($type -eq 'DevToolsClient') { $type = "DevTools.$type" }
            if ($type -eq 'RequestContext') { $type = 'IRequestContext' }
            $name = "CefSharp.$($type)::$method"
            $key = if ($overloads.ContainsKey($member)) { $overloads[$member] } else { $name }
            $items = @($members["$asset/$key"] | Where-Object { $_.name -ceq $name })
            if ($items.Count -ne 1) { throw "Unknown or ambiguous portable API $member." }
            [ordered]@{ asset = $asset; token = $items[0].token; name = $name; member = $member; evidence = $group.evidence }
        }
    }
    [ordered]@{
        inventoryCategories = $categories
        inventoryCount = $inventory.entries.Count
        windows = @{ rid = 'win-x64'; tfm = 'net8.0-windows'; host = 'WPF'; members = @($windows) }
        portable = @{ rids = @('win-x64', 'linux-x64', 'osx-arm64'); tfm = 'net8.0'; host = 'OffScreen'; members = @($portable) }
    }
}

function Assert-RuntimeCoverage([string] $ProfileDirectory, $Report, [string] $Rid) {
    $known = @{}
    foreach ($entry in (Get-Content -Raw "$ProfileDirectory/runtime-gaps.json" | ConvertFrom-Json)) {
        if ($Rid -notin $entry.rids) { continue }
        foreach ($member in $entry.members) {
            $known.Add("$($entry.caller)/$($member.token)", $member)
        }
    }
    foreach ($caller in $Report.references) {
        foreach ($reference in $caller.references) {
            if ($reference.target) { continue }
            $key = "$($caller.assembly)/$($reference.token)"
            if (!$known.ContainsKey($key) -or $reference.signature -cne $known[$key].signature) {
                throw "Unexpected unresolved Runtime reference $key on $Rid ($($reference.signature))."
            }
            $reference.impact = $known[$key].impact
            $known.Remove($key)
        }
    }
    if ($known.Count) { throw "Stale Runtime gaps on $Rid ($($known.Keys -join ', '))." }
}
