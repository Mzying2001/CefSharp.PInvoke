[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Rid,
    [ValidateSet('Wpf', 'WinForms', 'OffScreen')]
    [string] $Control,
    [string] $PackageFeed,
    [string] $PackageManifest,
    [string] $OutputRoot
)

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/switch-fixture.ps1"

if (!$IsWindows -or ![Environment]::Is64BitProcess -or ![Environment]::UserInteractive) {
    throw 'Switch requires a Windows desktop and 64-bit PowerShell.'
}

$fixtures = Join-Path $repoRoot 'tests/Switch'
$baseline = Get-Content -LiteralPath "$fixtures/fixture.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$hostsLock = Get-Content -LiteralPath "$fixtures/hosts.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$inputs = $baseline.files + $hostsLock.files
$projects = [ordered]@{ Wpf = 'OfficialFixture'; WinForms = 'WinFormsFixture'; OffScreen = 'OffScreenFixture' }
. "$PSScriptRoot/windows-feed.ps1"
$run = if ($OutputRoot) {
    [IO.Path]::GetFullPath($OutputRoot)
} else {
    Join-Path $repoRoot "artifacts/$Rid/switch/$([guid]::NewGuid().ToString('N').Substring(0, 12))"
}
$contract = Read-WindowsFeed $PackageFeed $PackageManifest $Rid
$PackageFeed = (Resolve-Path $PackageFeed).Path
$version = $contract.packageVersion
$report = [ordered]@{
    packages = $contract.packages
    status = 'failed'
    commit = (git -C $repoRoot rev-parse HEAD)
    upstreamCommit = $versions.upstreamCommit
    officialVersion = $versions.officialVersion
    packageVersion = $version
    rid = $Rid
    tfm = $baseline.tfm
    cefVersion = $versions.cef.version
    os = [Environment]::OSVersion.VersionString
    apiVersion = $versions.cef.apiVersion
    cefCommit = $versions.cef.distributions[$Rid].commit
    apiHash = $versions.cef.distributions[$Rid].apiHash
    sdk = (dotnet --version)
    session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    display = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
    hosts = [ordered]@{}
}

function Copy-FixtureInputs([string] $Source, [string] $ProjectName) {
    foreach ($file in $inputs.GetEnumerator()) {
        if (!$file.Key.StartsWith("$ProjectName/") -and $file.Key -notin
            'BrowserChecks.cs', 'OfficialFixture/Fixture.html', 'OfficialFixture/plugins/FrozenPlugin.dll') { continue }
        $destination = Join-Path $Source $file.Key
        New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $fixtures $file.Key) -Destination $destination
        Assert-FileHash $destination $file.Value
    }
}

function Set-ReplacementReferences([string] $Project, [string] $Component) {
    $files = @($Project)
    if ($Component -eq 'OffScreen') { $files += Join-Path (Split-Path $Project) 'Directory.Packages.props' }
    foreach ($file in $files) {
        $text = [IO.File]::ReadAllText($file)
        $names = if ($Component -eq 'Wpf') { 'Common', 'Wpf' } else { $Component }
        foreach ($name in $names) {
            $element = if ($file.EndsWith('.props')) { 'PackageVersion' } else { 'PackageReference' }
            $original = "<$element Include=""CefSharp.$name.NETCore"""
            if ($Component -ne 'OffScreen' -or $element -eq 'PackageVersion') {
                $original += " Version=""[$($versions.officialVersion)]"""
            }
            if (!$text.Contains($original)) { throw "Missing $original in $file." }
            $updated = $original.Replace('CefSharp.', 'CefSharp.PInvoke.').Replace('.NETCore', '').Replace($versions.officialVersion, $version)
            $text = $text.Replace($original, $updated)
        }
        $attr = if ($Component -eq 'OffScreen' -and $element -eq 'PackageReference') { '' } else { " Version=""[$version]""" }
        $native = "<$element Include=""CefSharp.PInvoke.Native.$Rid""$attr />"
        $text = $text.Replace($updated + ' />', $updated + ' />' + $native)
        [IO.File]::WriteAllText($file, $text)
    }
}

function Invoke-SwitchPhase([string] $Component, [string] $ProjectName, [string] $Phase) {
    $directory = Join-Path $run "$Component/$Phase"
    $source = Join-Path $directory 'source'
    $project = Join-Path $source "$ProjectName/$ProjectName.csproj"
    $publish = Join-Path $directory 'publish'
    $evidence = Join-Path $directory 'evidence'
    $packages = Join-Path $directory 'packages'
    Write-Host "Checking $Component $Phase in $directory"
    Copy-FixtureInputs $source $ProjectName

    Copy-Item $plugin "$source/OfficialFixture/plugins/FrozenPlugin.dll" -Force
    $helper = $baseline.helperPath
    $restore = @('--locked-mode', '--source', "$run/official-feed")
    if ($Rid -ne 'win-x64') { $restore[0] = '--force-evaluate' }
    if ($Phase -eq 'replacement') {
        Set-ReplacementReferences $project $Component
        $helper = "$ProjectName.exe"
        $restore = @('--force-evaluate', '--source', $PackageFeed)
    }
    Invoke-Dotnet restore $project --packages $packages --configfile "$run/NuGet.Config" @restore @targetProperties '-p:NuGetAudit=false' | Out-Host
    Invoke-Dotnet publish $project --no-restore -c Release @targetProperties -o $publish | Out-Host

    $projectRoot = Split-Path $project
    if ($Phase -ne 'replacement') {
        Assert-FileHash $project $inputs["$ProjectName/$ProjectName.csproj"]
        if ($Rid -eq 'win-x64') { Assert-FileHash "$projectRoot/packages.lock.json"  $inputs["$ProjectName/packages.lock.json"] }
    }
    Assert-FileHash "$publish/plugins/FrozenPlugin.dll" $report.pluginSha256
    $browser = Invoke-HostFixture $publish "$ProjectName.exe" $evidence $helper
    $processes = Get-Content -LiteralPath "$evidence/processes.json" -Raw | ConvertFrom-Json -AsHashtable
    return [ordered]@{
        browser = $browser
        processes = $processes
        projectSha256 = (Get-FileHash -LiteralPath $project).Hash
        lockSha256 = (Get-FileHash -LiteralPath "$projectRoot/packages.lock.json").Hash
    }
}

New-Item -ItemType Directory -Path "$run/official-feed" | Out-Null
Write-Host "Switch results in $run"
try {
    '<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>' |
        Set-Content -LiteralPath "$run/NuGet.Config" -Encoding utf8
    foreach ($file in $inputs.GetEnumerator()) { Assert-FileHash (Join-Path $fixtures $file.Key) $file.Value }
    foreach ($package in $versions.packages + $versions.fixturePackages) {
        Copy-Item -LiteralPath (Get-OfficialPackage $package.id) -Destination "$run/official-feed"
    }
    $arch = $Rid.Split('-')[1]
    $targetProperties = @("-p:RuntimeIdentifier=$Rid", "-p:Platform=$arch", "-p:PlatformTarget=$arch")
    $plugin = Get-SwitchPlugin $Rid $run
    $report.pluginSha256 = (Get-FileHash $plugin).Hash.ToLowerInvariant()
    foreach ($entry in $projects.GetEnumerator()) {
        if ($Control -and $Control -ne $entry.Key) { continue }
        $phases = [ordered]@{}
        $report.hosts[$entry.Key] = $phases
        foreach ($phase in 'official', 'replacement', 'restored') {
            $phases[$phase] = Invoke-SwitchPhase $entry.Key $entry.Value $phase
        }
    }
    $report.status = 'comparing'
}
catch {
    $report.error = $_.Exception.Message
    throw
}
finally {
    Write-Json "$run/switch-report.json" $report
}
$requested = @($report.hosts.Keys)
& python -B "$fixtures/verify_report.py" $run @requested
if ($LASTEXITCODE -ne 0) { throw "Windows switch comparison failed. See $run/switch-report.json" }
Write-Host "Windows host switch checks passed. See $run/switch-report.json"
