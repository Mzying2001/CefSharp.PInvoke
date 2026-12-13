[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64')]
    [string] $Rid,
    [switch] $Smoke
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
$runtimeId = 'CefSharp.PInvoke.Runtime'
$runtimeAsset = "runtimes/$Rid/lib/net462/$runtimeName"
$runtimeHash = (Get-FileHash -LiteralPath "$run/runtime/$runtimeName").Hash
$runtimePayload = @{ $runtimeAsset = $runtimeHash }
foreach ($backend in 'Backend.Cef.dll', 'Backend.Cef.Interop.dll', 'Backend.Ipc.dll', 'Backend.Platform.dll') {
    $runtimePayload["runtimes/$Rid/lib/net462/$backend"] = (Get-FileHash -LiteralPath "$run/runtime/$backend").Hash
}
foreach ($doc in 'CefSharp.Core.Runtime.xml', 'Backend.Cef.xml') {
    $runtimePayload["runtimes/$Rid/lib/net462/$doc"] = (Get-FileHash -LiteralPath "$run/runtime/$doc").Hash
}
$runtimePayload['lib/net462/_._'] = (Get-FileHash -LiteralPath "$repoRoot/packaging/Windows/_._").Hash
foreach ($file in 'PackageGuard.targets', 'CefSharp.PInvoke.PackageGuard.dll',
    'CefSharp.PInvoke.PackageGuard.deps.json', 'CefSharp.PInvoke.PackageGuard.runtimeconfig.json') {
    $runtimePayload["tools/guard/$file"] = (Get-FileHash -LiteralPath "$run/guard/$file").Hash
}
$targets = "$runtimeId.targets"
$runtimePayload["buildTransitive/net462/$targets"] = (Get-FileHash -LiteralPath "$repoRoot/packaging/Windows/$targets").Hash
$cef = Get-LockedPackage 'chromiumembeddedframework.runtime.win-x64'
foreach ($asset in $cef.winX64Assets.Keys) {
    $name = $asset -replace '^(runtimes/win-x64/native|CEF/win-x64)/', ''
    $runtimePayload["tools/$Rid/subprocess/$name"] = $cef.winX64Assets[$asset]
}
foreach ($name in 'Backend.Cef.dll', 'Backend.Cef.Interop.dll', 'Backend.Ipc.dll', 'Backend.Platform.dll',
    'Backend.Renderer.dll', 'Backend.Subprocess.exe', 'Backend.Subprocess.dll', 'Backend.Subprocess.deps.json',
    'Backend.Subprocess.runtimeconfig.json', 'CEF-LICENSE.txt', 'CEF-CREDITS.html', 'CefSharp-LICENSE.txt') {
    $runtimePayload["tools/$Rid/subprocess/$name"] = (Get-FileHash -LiteralPath "$run/subprocess/$name").Hash
}
foreach ($file in 'Bootstrap.dll', 'Backend.Entry.dll', 'bootstrap.exe', 'bootstrapc.exe') {
    $runtimePayload["tools/$Rid/bootstrap/$file"] = (Get-FileHash -LiteralPath "$run/bootstrap/$file").Hash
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
$facades = @{}
$packageFiles = @(
    foreach ($component in 'Common', 'Wpf', 'WinForms', 'OffScreen') {
        $id = "CefSharp.PInvoke.$component"
        $locked = Get-LockedPackage "CefSharp.$component"
        $expected = @{ 'LICENSE' = (Get-FileHash -LiteralPath "$inputRoot/LICENSE").Hash }
        foreach ($asset in $locked.winX64Assets.Keys | Where-Object { $_ -like 'lib/net462/*.dll' }) {
            $expected[$asset] = $locked.winX64Assets[$asset]
            $facades[$asset] = $expected[$asset]
        }
        @{ id = $id; files = @(Read-PackageManifest "$run/feed/$id.$version.nupkg" $expected) }
    }
    @{ id = $runtimeId; files = @(Read-PackageManifest "$run/feed/$runtimeId.$version.nupkg" $runtimePayload) }
)

$workspace = [IO.Directory]::CreateTempSubdirectory('CefSharp-').FullName
$project = Join-Path $workspace 'PackageConsumer.csproj'
Copy-Item "$repoRoot/tests/Packaging/PackageConsumer/*.cs*" -Destination $workspace
$reports = foreach ($component in 'Wpf', 'WinForms', 'OffScreen') {
    $entryId = "CefSharp.PInvoke.$component"
    $consumer = Join-Path $run $component
    $publish = Join-Path $workspace "$component/浏览器 发布"
    $work = (New-Item -ItemType Directory -Path "$workspace/$component/工作 目录").FullName
    $properties = @("-p:CefSharpPInvokePackageVersion=$version", "-p:CefSharpComponent=$component",
        "-p:BaseIntermediateOutputPath=$consumer/obj/", "-p:BaseOutputPath=$consumer/bin/")
    Invoke-Dotnet restore $project --packages "$consumer/cache" --configfile "$run/NuGet.Config" @properties | Out-Host
    Invoke-Dotnet publish $project --no-restore -c Release -o $publish @properties | Out-Host

    $assets = Get-Content -LiteralPath "$consumer/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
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
        throw "Expected only $entryId as a direct reference."
    }
    $commonKey = "CefSharp.PInvoke.Common/$version"
    $info = 'System.Runtime.InteropServices.RuntimeInformation/4.3.0'
    $expectedKeys = @($entryKey, $runtimeKey, $commonKey, $info)
    if ((Compare-Object $expectedKeys @($assets.libraries.Keys)) -or (Compare-Object $expectedKeys @($target.Keys))) {
        throw "Unexpected restore graph for $entryId : $($assets.libraries.Keys -join ', ')"
    }
    $managed = @('lib/net462/CefSharp.dll', 'lib/net462/CefSharp.Core.dll', "lib/net462/CefSharp.$component.dll")
    foreach ($kind in 'compile', 'runtime') {
        $selected = @($target[$entryKey][$kind].Keys) + @($target[$commonKey][$kind].Keys)
        if (Compare-Object $managed $selected -CaseSensitive) { throw "Unexpected $kind assets for $entryId" }
    }
    $runtimeDlls = @($runtimePayload.Keys | Where-Object { $_.StartsWith('runtimes/') -and $_.EndsWith('.dll') })
    if ((Compare-Object $runtimeDlls @($target[$runtimeKey].runtime.Keys) -CaseSensitive) -or
        (Compare-Object @('lib/net462/_._') @($target[$runtimeKey].compile.Keys) -CaseSensitive)) {
        throw "Unexpected Runtime assets for $entryId."
    }

    foreach ($asset in $managed) {
        Assert-FileHash (Join-Path $publish ([IO.Path]::GetFileName($asset))) $facades[$asset]
    }
    $publishedRuntime = @(Get-ChildItem -LiteralPath $publish -Filter $runtimeName -File -Recurse)
    if ($publishedRuntime.Count -ne 1 -or $publishedRuntime[0].DirectoryName -ne $publish) {
        throw 'Expected a single Runtime beside the published executable.'
    }
    Assert-FileHash $publishedRuntime[0].FullName $runtimeHash
    # NuGet keeps the XML documentation in the package cache for the IDE.
    foreach ($asset in $runtimePayload.Keys) {
        if ($asset -in $runtimeDlls) {
            Assert-FileHash (Join-Path $publish ([IO.Path]::GetFileName($asset))) $runtimePayload[$asset]
        }
        elseif ($asset.StartsWith("tools/$Rid/subprocess/")) {
            Assert-FileHash (Join-Path $publish $asset.Substring("tools/$Rid/".Length)) $runtimePayload[$asset]
        }
    }
    if ($runtimeHash -eq $common.winX64Assets["CefSharp/x64/$runtimeName"]) {
        throw 'The published Runtime is the upstream mixed-mode assembly.'
    }
    $deps = Get-Content -Raw -LiteralPath "$publish/subprocess/Backend.Subprocess.deps.json" | ConvertFrom-Json -AsHashtable
    $helperGraph = $deps.targets[$deps.runtimeTarget.name]
    $helperNames = @($helperGraph.Values | ForEach-Object { $_.runtime.Keys } |
        ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object -Unique)
    $expectedHelper = @('Backend.Cef', 'Backend.Cef.Interop', 'Backend.Platform', 'Backend.Ipc',
        'Backend.Renderer', 'Backend.Subprocess')
    if (Compare-Object $expectedHelper $helperNames) { throw "Unexpected subprocess dependencies: $helperNames" }

    $sources = @{}
    foreach ($key in $target.Keys) {
        foreach ($asset in $target[$key].runtime.Keys) {
            $sources[[IO.Path]::GetFileName($asset)] = "$key/$asset"
        }
    }
    foreach ($asset in $runtimePayload.Keys | Where-Object { $_.StartsWith("tools/$Rid/subprocess/") }) {
        $sources[$asset.Substring("tools/$Rid/".Length)] = "$runtimeKey/$asset"
    }
    $bootFiles = @{
        'PackageConsumer.exe' = 'bootstrap/bootstrapc.exe'
        'PackageConsumer.dll' = 'bootstrap/Bootstrap.dll'
        'Backend.Entry.dll' = 'bootstrap/Backend.Entry.dll'
        'chrome_elf.dll' = 'subprocess/chrome_elf.dll'
    }
    foreach ($item in $bootFiles.GetEnumerator()) {
        $member = "tools/$Rid/$($item.Value)"
        Assert-FileHash "$publish/$($item.Key)" $runtimePayload[$member]
        $sources[$item.Key] = "$runtimeKey/$member"
    }
    if ((Get-Content -Raw "$publish/PackageConsumer.exe.cef").Trim() -ne 'subprocess') { throw 'Wrong CEF deployment directory.' }
    foreach ($suffix in '.managed.exe', '.exe.cef', '.exe.config', '.pdb') { $sources["PackageConsumer$suffix"] = 'PackageConsumer.csproj' }
    $manifest = @(Get-ChildItem -LiteralPath $publish -File -Recurse | Sort-Object FullName | ForEach-Object {
        if ($_.Name -match '^(CefSharp\.BrowserSubprocess|ijwhost|TestRuntime)') {
            throw "Unexpected publish asset $($_.FullName)."
        }
        $relative = [IO.Path]::GetRelativePath($publish, $_.FullName).Replace('\', '/')
        if (!$sources.Contains($relative)) { throw "Unexpected publish asset $relative." }
        @{
            path = $relative
            source = $sources[$relative]
            attributes = $_.Attributes.ToString()
            sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant()
        }
    })

    $baselinePath = Join-Path $repoRoot "contracts/$($versions.contractProfile)/official-win-x64.json"
    $baseline = Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json -AsHashtable
    $expectedVersion = $baseline.cef.CefSharpVersion
    $stdout = "$consumer/browser.json"
    $stderr = "$consumer/browser.log"
    $browser = Start-Process -FilePath "$publish/PackageConsumer.exe" -WorkingDirectory $work -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -WindowStyle Hidden
    try {
        if (!$browser.WaitForExit(45000)) {
            Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -eq $browser.Id -or $_.ExecutablePath -like "$publish\*" -or $_.ParentProcessId -eq $browser.Id } |
                Select-Object ProcessId, ParentProcessId, ExecutablePath, CommandLine | ConvertTo-Json | Set-Content "$consumer/failure-tree.json"
            $browser.Kill($true)
            throw "Browser timeout. See $consumer."
        }
        if ($browser.ExitCode -ne 0) { throw "Browser failed. See $stderr. $(Get-Content $stderr -First 20)" }
        $process = Get-Content $stdout -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
        $process.exitCode = $browser.ExitCode
        if (!$process.restrictedRenderer -or $process.rendererPath -ne [IO.Path]::GetFullPath("$publish/PackageConsumer.exe") -or
            $process.javascript -cne '页面 42' -or (Get-Process -Id $process.rendererPid -ErrorAction SilentlyContinue)) {
            throw "Incorrect renderer or failed shutdown. See $stdout."
        }
        $remaining = @(Get-Process -Name PackageConsumer -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $process.rendererPath })
        if ($remaining.Count) { throw "Orphan helper in $publish." }
    }
    finally {
        $browser.Dispose()
        if (Test-Path "$publish/cef.log") { Copy-Item "$publish/cef.log" $consumer }
        if (Test-Path "$work/cef.log") { Copy-Item "$work/cef.log" $consumer }
    }
    if ($process.exitCode -ne 0 -or -not $process.is64BitProcess -or $process.getter -cne $expectedVersion) {
        throw "Published getter did not match the official value '$expectedVersion'. See $stdout."
    }
    if ($process.library -ne [IO.Path]::GetFullPath("$publish/subprocess/libcef.dll")) {
        throw "Unexpected loaded CEF module: $($process.library)"
    }
    Assert-ProbeAssembly $process $publishedRuntime[0].FullName $runtimeHash
    foreach ($asset in $managed) {
        Assert-ProbeAssembly $process (Join-Path $publish ([IO.Path]::GetFileName($asset))) $facades[$asset]
    }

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
        publishedFiles = $manifest
        process = $process
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$consumer/publish-manifest.json" -Encoding utf8
    $report
}
$reports | ConvertTo-Json -Depth 10 | Set-Content "$run/deployment-report.json"
if (!$Smoke) {
    & python -B "$repoRoot/tests/Packaging/verify_failures.py" $run $Rid "$workspace/OffScreen/浏览器 发布"
    if ($LASTEXITCODE -ne 0) { throw "Deployment fault checks failed for $Rid. See $run/failures." }
}
[IO.Directory]::Delete($workspace, $true)
$official = foreach ($package in $versions.packages) {
    if ($package.id -eq 'CefSharp.Common' -or $package.id -like 'chromiumembeddedframework.runtime.*') {
        Get-OfficialPackage $package.id
    }
}
& python -B "$repoRoot/tests/Packaging/verify_conflicts.py" $run $Rid $version @official
if ($LASTEXITCODE -ne 0) { throw "Package conflict checks failed for $Rid." }
$report = [ordered]@{ status = 'passed'; packages = $packageFiles; consumers = $reports }
$reportPath = Join-Path $run 'package-publish.json'
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Host "Package restore, publish and Runtime load checks passed."
Write-Host $reportPath
