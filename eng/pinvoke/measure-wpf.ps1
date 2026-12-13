[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/switch-fixture.ps1"

$root = [IO.Path]::GetFullPath($OutputRoot)
$versions = Get-Content "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$profile = Get-Content "$PSScriptRoot/../../tests/Switch/evidence/win-x64/performance-thresholds.json" -Raw |
    ConvertFrom-Json -AsHashtable
$counts = $profile.repetitions
& "$PSScriptRoot/verify-switch.ps1" -Control Wpf -OutputRoot "$root/switch"
$verified = Get-Content "$root/switch/switch-report.json" -Raw | ConvertFrom-Json -AsHashtable

foreach ($phase in 'official', 'replacement') {
    $deployment = "$root/switch/Wpf/$phase/publish"
    $expected = $verified.hosts.Wpf[$phase].browser
    $native = @($expected.modules | Where-Object { [IO.Path]::GetFileName($_) -eq 'libcef.dll' })
    if ($native.Count -ne 1) { throw "Expected one verified CEF library for $phase." }
    $hash = (Get-FileHash -LiteralPath (Join-Path $deployment $native[0])).Hash.ToLowerInvariant()
    $environment = Get-FixtureEnvironment $versions $hash
    $environment.commit = $verified.commit
    $environment.packageVersion = if ($phase -eq 'official') { $verified.officialVersion } else { $verified.packageVersion }
    New-Item -ItemType Directory -Path "$root/$phase" | Out-Null
    Write-Json "$root/$phase/environment.json" $environment

    for ($index = 1; $index -le $counts.coldProcesses + 1; $index++) {
        $cold = $index -le $counts.coldProcesses
        $name = if ($cold) { 'cold-{0:d2}' -f $index } else { 'loop' }
        $iterations = if ($cold) { $counts.coldBrowsersPerProcess } else { $counts.loopBrowsersPerProcess }
        $timeout = if ($cold) { 60 } else { 300 }
        $trial = Invoke-HostFixture $deployment 'OfficialFixture.exe' "$root/$phase/$name" $expected.helperPath $iterations $timeout
        foreach ($key in 'cef', 'plugin', 'assemblies', 'javascript', 'dpi') {
            if (($trial[$key] | ConvertTo-Json -Compress) -cne ($expected[$key] | ConvertTo-Json -Compress)) {
                throw "$phase/$name differs from the validated WPF deployment in $key."
            }
        }
        if ($native[0] -notin $trial.modules) { throw "Missing verified CEF library for $phase/$name." }
        Write-Host "Measured $phase/$name ($iterations browsers)"
    }
}
