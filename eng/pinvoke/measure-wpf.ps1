[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Rid,
    [Parameter(Mandatory)]
    [string] $OutputRoot,
    [string] $PackageFeed,
    [string] $PackageManifest,
    [switch] $Repeatability
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/switch-fixture.ps1"

$root = [IO.Path]::GetFullPath($OutputRoot)
if ($Repeatability -and (Test-Path -LiteralPath $root)) { throw 'Use a fresh output directory for repeatability.' }
$versions = Get-Content "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$profile = Get-Content "$PSScriptRoot/../../tests/Switch/evidence/win-x64/performance-profile.json" -Raw |
    ConvertFrom-Json -AsHashtable
$counts = $profile.repetitions
& "$PSScriptRoot/verify-switch.ps1" -Rid $Rid -Control Wpf -OutputRoot "$root/switch" -PackageFeed $PackageFeed -PackageManifest $PackageManifest
$verified = Get-Content "$root/switch/switch-report.json" -Raw | ConvertFrom-Json -AsHashtable

function Measure-WpfPair([string] $Directory) {
    foreach ($phase in 'official', 'replacement') {
        $deployment = "$root/switch/Wpf/$phase/publish"
        $expected = $verified.hosts.Wpf[$phase].browser
        $native = @($expected.modules | Where-Object { [IO.Path]::GetFileName($_) -eq 'libcef.dll' })
        if ($native.Count -ne 1) { throw "Expected one verified CEF library for $phase." }
        $hash = (Get-FileHash -LiteralPath (Join-Path $deployment $native[0])).Hash.ToLowerInvariant()
        $environment = Get-FixtureEnvironment $versions $hash
        $environment.commit = $verified.commit
        $environment.packageVersion = if ($phase -eq 'official') { $verified.officialVersion } else { $verified.packageVersion }
        New-Item -ItemType Directory -Path "$directory/$phase" | Out-Null
        Write-Json "$directory/$phase/environment.json" $environment

        for ($index = 1; $index -le $counts.coldProcesses + 1; $index++) {
            $cold = $index -le $counts.coldProcesses
            $name = if ($cold) { 'cold-{0:d2}' -f $index } else { 'loop' }
            $iterations = if ($cold) { $counts.coldBrowsersPerProcess } else { $counts.loopBrowsersPerProcess }
            $timeout = if ($cold) { 60 } else { 300 }
            $trial = Invoke-HostFixture $deployment 'OfficialFixture.exe' "$directory/$phase/$name" $expected.helperPath $iterations $timeout
            foreach ($key in 'cef', 'plugin', 'assemblies', 'javascript', 'dpi') {
                if (($trial[$key] | ConvertTo-Json -Compress) -cne ($expected[$key] | ConvertTo-Json -Compress)) {
                    throw "$phase/$name differs from the validated WPF deployment in $key."
                }
            }
            if ($native[0] -notin $trial.modules) { throw "Missing verified CEF library for $phase/$name." }
            Write-Host "Measured $phase/$name ($iterations browsers)"
        }
    }
}

if ($Repeatability) {
    foreach ($index in 1..3) {
        Write-Host "Measuring WPF pair $index of 3"
        Measure-WpfPair "$root/pair-$index"
    }
    & python -B "$PSScriptRoot/../../tests/Switch/performance.py" $root --wpf-series $verified.commit
    if ($LASTEXITCODE -ne 0) { throw "WPF repeatability failed. See $root/performance.json" }
} else {
    Measure-WpfPair $root
}
