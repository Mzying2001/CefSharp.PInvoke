param([Parameter(Mandatory)][string] $ContractDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$contracts = Get-Content -Raw -LiteralPath (Join-Path $ContractDirectory 'api.json') | ConvertFrom-Json -AsHashtable
$behavior = Get-Content -Raw -LiteralPath (Join-Path $ContractDirectory 'behavior.json') | ConvertFrom-Json -AsHashtable
$shared = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($name in $behavior.portableMembers) {
    if (!$shared.Add($name)) { throw "Duplicate portable API $name" }
}

function New-Entry($Assembly, $Member, [string] $Name, [string] $Kind) {
    $signature = if ($Member.Contains('signature')) { $Member.signature.display } else { '' }
    $category = if ($Assembly.asset.package -eq 'CefSharp.Wpf.NETCore' -or $Assembly.asset.package -eq 'CefSharp.WinForms.NETCore' -or
        $Assembly.asset.path -like '*BrowserSubprocess*' -or $signature -match 'System\.(Windows|Drawing)\.') {
        'windowsOnly'
    }
    elseif ($shared.Contains($Name)) { 'crossPlatform' }
    else { 'pendingPort' }

    [ordered]@{
        package = $Assembly.asset.package
        path = $Assembly.asset.path
        token = $Member.token
        name = $Name
        kind = $Kind
        category = $category
    }
}

$kinds = [ordered]@{ methods = 'method'; fields = 'field'; properties = 'property'; events = 'event' }
$entries = foreach ($assembly in $contracts.assemblies) {
    if ($assembly.asset.role -ne 'reference') { continue }
    foreach ($type in $assembly.types) {
        if (!$type.visible) { continue }
        New-Entry $assembly $type $type.name 'type'
        foreach ($kind in $kinds.Keys) {
            foreach ($member in $type[$kind]) {
                if ($member.visible) {
                    New-Entry $assembly $member "$($type.name)::$($member.name)" $kinds[$kind]
                }
            }
        }
    }
    foreach ($forwarded in $assembly.exportedTypes) {
        if ($forwarded.forwarded -or $forwarded.flags -match '\b(Nested)?Public\b') {
            $name = if ($forwarded.namespace) { "$($forwarded.namespace).$($forwarded.name)" } else { $forwarded.name }
            New-Entry $assembly $forwarded $name 'exportedType'
        }
    }
}

$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($entry in $entries) { [void] $names.Add($entry.name) }
foreach ($name in @($shared) + @($behavior.scenarios | ForEach-Object { $_.api })) {
    if (!$names.Contains($name)) { throw "Unknown API $name in behavior.json" }
}

$lf = [string][char]10
$lines = $entries | ForEach-Object { $_ | ConvertTo-Json -Compress }
$content = '{"schemaVersion":1,"entries":[' + $lf + ($lines -join (',' + $lf)) + $lf + ']}' + $lf
[IO.File]::WriteAllText((Join-Path (Resolve-Path -LiteralPath $ContractDirectory).Path 'api-inventory.json'),
    $content, [Text.UTF8Encoding]::new($false))
$entries | Group-Object { $_.category } | Select-Object Name, Count
