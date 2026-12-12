[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64')]
    [string] $Rid
)

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/binding-probe.ps1"

function Read-PackageManifest([string] $Path, [hashtable] $Expected) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $files = @($zip.Entries | Where-Object {
            $_.FullName -notmatch '^(?:_rels/|package/services/metadata/|\[Content_Types\]\.xml$)' -and
                $_.FullName -notlike '*.nuspec'
        })
        if (Compare-Object @($Expected.Keys) @($files.FullName) -CaseSensitive) {
            throw "Unexpected payload in $Path."
        }

        foreach ($file in $files) {
            $stream = $file.Open()
            try {
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
                if ($Expected[$file.FullName] -ne $hash) {
                    throw "Unexpected hash for $($file.FullName) in $Path."
                }
                @{ path = $file.FullName; sha256 = $hash }
            }
            finally {
                $stream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

$run = Join-Path $runtimeArtifacts "$Rid/packaging/$([guid]::NewGuid().ToString('N'))"
& "$PSScriptRoot/pack.ps1" -Rid $Rid -Configuration Release -OutputRoot $run
$version = Invoke-Dotnet msbuild $runtimeProject -nologo '-getProperty:Version'
$runtimeId = 'Team.CefSharp.PInvoke.Runtime'
$entryId = 'Team.CefSharp.PInvoke.Wpf'
$runtimeAsset = "runtimes/$Rid/lib/net462/$runtimeName"
$runtimeHash = (Get-FileHash -LiteralPath "$run/runtime/$runtimeName").Hash
$runtimePayload = @{ $runtimeAsset = $runtimeHash }
foreach ($backend in 'Backend.Cef.dll', 'Backend.Cef.Interop.dll', 'Backend.Ipc.dll', 'Backend.Platform.dll') {
    $runtimePayload["runtimes/$Rid/lib/net462/$backend"] = (Get-FileHash -LiteralPath "$run/runtime/$backend").Hash
}
$runtimePayload['lib/net462/_._'] = (Get-FileHash -LiteralPath "$repoRoot/packaging/Windows/_._").Hash
$targets = "$runtimeId.targets"
$runtimePayload["buildTransitive/net462/$targets"] = (Get-FileHash -LiteralPath "$repoRoot/packaging/Windows/$targets").Hash
$cef = Get-LockedPackage 'chromiumembeddedframework.runtime.win-x64'
foreach ($asset in $cef.winX64Assets.Keys) {
    $name = $asset -replace '^(runtimes/win-x64/native|CEF/win-x64)/', ''
    $runtimePayload["tools/$Rid/subprocess/$name"] = $cef.winX64Assets[$asset]
}
foreach ($name in 'Backend.Cef.dll', 'Backend.Cef.Interop.dll', 'Backend.Ipc.dll', 'Backend.Platform.dll',
    'Backend.Renderer.dll', 'Backend.Subprocess.exe', 'Backend.Subprocess.dll', 'Backend.Subprocess.deps.json',
    'Backend.Subprocess.runtimeconfig.json', 'CEF-LICENSE.txt') {
    $runtimePayload["tools/$Rid/subprocess/$name"] = (Get-FileHash -LiteralPath "$run/subprocess/$name").Hash
}
# A console apphost can open a terminal and interrupt focus during renderer startup.
$reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead("$run/subprocess/Backend.Subprocess.exe"))
try {
    if ($reader.PEHeaders.PEHeader.Subsystem -ne [System.Reflection.PortableExecutable.Subsystem]::WindowsGui) {
        throw 'The Windows browser helper must be a GUI executable.'
    }
}
finally { $reader.Dispose() }

$common = Get-LockedPackage 'CefSharp.Common'
$entryPayload = @{}
$packageFiles = @(
    foreach ($component in 'Common', 'Wpf', 'WinForms', 'OffScreen') {
        $id = "Team.CefSharp.PInvoke.$component"
        $locked = Get-LockedPackage "CefSharp.$component"
        $expected = @{ 'LICENSE' = (Get-FileHash -LiteralPath "$inputRoot/LICENSE").Hash }
        foreach ($asset in $locked.winX64Assets.Keys | Where-Object { $_ -like 'lib/net462/*.dll' }) {
            $expected[$asset] = $locked.winX64Assets[$asset]
            if ($component -in 'Common', 'Wpf') { $entryPayload[$asset] = $expected[$asset] }
        }
        @{ id = $id; files = @(Read-PackageManifest "$run/feed/$id.$version.nupkg" $expected) }
    }
    @{ id = $runtimeId; files = @(Read-PackageManifest "$run/feed/$runtimeId.$version.nupkg" $runtimePayload) }
)

$project = Join-Path $repoRoot 'tests/Packaging/PackageConsumer/PackageConsumer.csproj'
$publish = Join-Path $run 'publish'
$properties = @("-p:CefSharpPInvokePackageVersion=$version", "-p:BaseIntermediateOutputPath=$run/consumer-obj/")
Invoke-Dotnet restore $project --packages "$run/consumer-cache" --configfile "$run/NuGet.Config" @properties
Invoke-Dotnet publish $project --no-restore -c Release -o $publish @properties

$assets = Get-Content -LiteralPath "$run/consumer-obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
$targetName = "net462/$Rid"
if (-not $assets.targets.Contains($targetName)) {
    $targetName = ".NETFramework,Version=v4.6.2/$Rid"
}
$target = $assets.targets[$targetName]
if ($null -eq $target) {
    throw "No net462/$Rid restore target. Available targets: $($assets.targets.Keys -join ', ')."
}
$entryKey = "$entryId/$version"
$runtimeKey = "$runtimeId/$version"
if ($target[$runtimeKey].runtime.Keys -cnotcontains $runtimeAsset) {
    throw "Restore did not select $runtimeAsset for $Rid."
}
$direct = $assets.project.frameworks.net462.dependencies
if ($direct.Count -ne 1 -or -not $direct.Contains($entryId)) {
    throw 'The consumer must restore through the WPF entry package.'
}
$forbidden = '^(CefSharp\.(Common|Wpf|WinForms|OffScreen)/|chromiumembeddedframework\.|.*TestRuntime)'
if (@($assets.libraries.Keys | Where-Object { $_ -match $forbidden }).Count -ne 0) {
    throw 'The restore graph contains an upstream runtime package or test Runtime.'
}
$compileAssets = @($target[$entryKey].compile.Keys) + @($target["Team.CefSharp.PInvoke.Common/$version"].compile.Keys)
$managed = @($entryPayload.Keys | Where-Object { $_ -like '*.dll' })
if (Compare-Object $managed $compileAssets -CaseSensitive) {
    throw 'Unexpected compile assets from the WPF entry package.'
}

foreach ($asset in $managed) {
    Assert-FileHash (Join-Path $publish ([IO.Path]::GetFileName($asset))) $entryPayload[$asset]
}
$publishedRuntime = @(Get-ChildItem -LiteralPath $publish -Filter $runtimeName -File -Recurse)
if ($publishedRuntime.Count -ne 1 -or $publishedRuntime[0].DirectoryName -ne $publish) {
    throw 'Expected a single Runtime beside the published executable.'
}
Assert-FileHash $publishedRuntime[0].FullName $runtimeHash
foreach ($asset in $runtimePayload.Keys) {
    if ($asset.StartsWith('runtimes/')) {
        Assert-FileHash (Join-Path $publish ([IO.Path]::GetFileName($asset))) $runtimePayload[$asset]
    }
    elseif ($asset.StartsWith("tools/$Rid/")) {
        Assert-FileHash (Join-Path $publish $asset.Substring("tools/$Rid/".Length)) $runtimePayload[$asset]
    }
}
if ($runtimeHash -eq $common.winX64Assets["CefSharp/x64/$runtimeName"]) {
    throw 'The published Runtime is the upstream mixed-mode assembly.'
}
$manifest = @(Get-ChildItem -LiteralPath $publish -File -Recurse | Sort-Object FullName | ForEach-Object {
    if ($_.Name -match '^(CefSharp\.BrowserSubprocess|ijwhost|TestRuntime)') {
        throw "Unexpected publish asset $($_.FullName)."
    }
    @{
        path = [IO.Path]::GetRelativePath($publish, $_.FullName)
        sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant()
    }
})

$baselinePath = Join-Path $repoRoot "tests/Switch/evidence/$Rid/smoke-1/browser.json"
$baseline = Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json -AsHashtable
$expectedVersion = $baseline.cef.CefSharpVersion
$process = Invoke-BindingProbe $publish 'PackageConsumer.exe' 'getter'
if ($process.exitCode -ne 0 -or -not $process.is64BitProcess -or $process.getter -cne $expectedVersion) {
    throw "Published getter did not match the official value '$expectedVersion'. See $publish/getter.json."
}
Assert-ProbeAssembly $process $publishedRuntime[0].FullName $runtimeHash
Assert-ProbeAssembly $process (Join-Path $publish 'CefSharp.Core.dll') $entryPayload['lib/net462/CefSharp.Core.dll']

$report = [ordered]@{
    status = 'passed'
    upstreamCommit = $versions.upstreamCommit
    officialVersion = $versions.officialVersion
    packageVersion = $version
    rid = $Rid
    framework = 'net462'
    os = [Environment]::OSVersion.VersionString
    directPackage = $entryId
    restoreTarget = $targetName
    restoreGraph = @($assets.libraries.Keys | Sort-Object)
    selectedRuntimeAsset = $runtimeAsset
    officialGetter = $expectedVersion
    packages = $packageFiles
    publishedFiles = $manifest
    process = $process
}
$reportPath = Join-Path $run 'package-publish.json'
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Host "Package restore, publish and Runtime load checks passed."
Write-Host $reportPath
