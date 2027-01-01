[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Rid,
    [string] $PackageFeed,
    [string] $PackageManifest,
    [switch] $Smoke
)

. "$PSScriptRoot/runtime-inputs.ps1"
. "$PSScriptRoot/windows-feed.ps1"
. "$PSScriptRoot/binding-probe.ps1"

$run = Join-Path $runtimeArtifacts "$Rid/packaging/$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $run | Out-Null
Write-Host "Windows packaging results in $run"
$contract = Read-WindowsFeed $PackageFeed $PackageManifest $Rid
Copy-Item -LiteralPath $PackageManifest -Destination "$run/package-contract.json"
$version = $contract.packageVersion
$feed = (Resolve-Path $PackageFeed).Path
$config = "$run/consumer.config"
'<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>' |
    Set-Content -LiteralPath $config
$workspace = [IO.Directory]::CreateTempSubdirectory('CefSharp-').FullName
$project = Join-Path $workspace 'PackageConsumer.csproj'
Get-ChildItem "$repoRoot/tests/Packaging/PackageConsumer" -File | Copy-Item -Destination $workspace
Copy-Item "$repoRoot/tests/Integration/OffScreenHost/ConsoleApplication.cs" -Destination "$workspace/ConsoleApplication.cs"
$plugin = Get-SwitchPlugin $Rid $run
New-Item -ItemType Directory -Path "$workspace/plugins" | Out-Null
Copy-Item $plugin "$workspace/plugins/FrozenPlugin.dll"
$baseline = Get-Content "$repoRoot/contracts/$($versions.contractProfile)/official-win-x64.json" -Raw | ConvertFrom-Json
$entries = @('Wpf', 'WinForms', 'OffScreen')
if ($contract.ContainsKey('rids')) {
    if (!$env:CefSharedOffScreen) { throw 'Set CefSharedOffScreen to the shared business DLL.' }
    & python -B "$repoRoot/tests/Packaging/check_selection.py" $feed $version "$run/selection.json"
    if ($LASTEXITCODE) { throw 'Cross-framework asset selection failed.' }
    $entries += 'Console'
}

function Assert-Layout($Folder, $Name, $Release, $Component, $Cache, $Assets) {
    $entry = "CefSharp.PInvoke.$Component"
    $managed = if ($Release) { 'managed/' } else { '' }
    $target = $Assets.targets["$tfm/$Rid"]
    $direct = $Assets.project.frameworks[$tfm].dependencies
    $keys = @($entry, 'CefSharp.PInvoke.Common', 'CefSharp.PInvoke.Runtime', "CefSharp.PInvoke.Native.$Rid") |
        ForEach-Object { "$_/$version" }
    $directCount = 2
    if (!$direct.Contains("CefSharp.PInvoke.Native.$Rid")) { throw 'Missing explicit Native package.' }
    if ($direct.Count -ne $directCount -or !$direct.Contains($entry) -or (Compare-Object $keys @($Assets.libraries.Keys)) -or
        (Compare-Object $keys @($target.Keys))) { throw "Unexpected $entry graph." }
    $deps = Get-Content "$Folder/$managed$Name.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $graph = $deps.targets[$deps.runtimeTarget.name]
    $runtimeKeys = @($keys)
    if ($consoleHost) {
        $runtimeKeys += 'SharedOffScreen/1.0.0.0'
        if (($deps | ConvertTo-Json -Depth 80) -match 'Microsoft.WindowsDesktop.App') { throw 'Console requires WindowsDesktop.' }
    }
    if (Compare-Object $runtimeKeys @($graph.Keys | Where-Object { $_ -notlike "$Name/*" })) { throw 'Unexpected application dependencies.' }
    $native = "CefSharp.PInvoke.Native.$Rid/$version/tools/$Rid"
    $sources = @{}
    foreach ($key in $keys) {
        if ($key.StartsWith('CefSharp.PInvoke.Native.')) { continue }
        $prefix = if ($key.StartsWith("$entry/")) { "ref/$tfm" } else { 'ref/net8.0' }
        $expected = if ($key.StartsWith("$entry/")) {
            "CefSharp.$Component"
        } elseif ($key.StartsWith('CefSharp.PInvoke.Runtime/')) { 'CefSharp.Core.Runtime' }
        else { 'CefSharp', 'CefSharp.Core' }
        $refs = @($expected | ForEach-Object { "$prefix/$_.dll" })
        if (Compare-Object $refs @($target[$key].compile.Keys)) { throw "Wrong compile assets for $key." }
        $implementations = @($target[$key].runtime.Keys)
        if (Compare-Object $implementations @($graph[$key].runtime.Keys)) { throw "Wrong deps.json for $key." }
        foreach ($asset in $implementations) {
            $path = $managed + [IO.Path]::GetFileName($asset)
            $sources.Add($path, "$key/$asset")
        }
    }
    $expectedFiles = @("CefSharp.$Component.dll", 'CefSharp.dll', 'CefSharp.Core.dll', $runtimeName,
        'Backend.Cef.dll', 'Backend.Cef.Interop.dll', 'Backend.Ipc.dll', 'Backend.Platform.dll', 'Backend.Renderer.dll')
    $difference = Compare-Object @($expectedFiles | ForEach-Object { "$managed$_" }) @($sources.Keys) -CaseSensitive
    if ($difference) { throw "Unexpected managed assets: $($difference | Out-String)" }
    if ($sources["$managed$runtimeName"] -ne "CefSharp.PInvoke.Runtime/$version/runtimes/$Rid/lib/net8.0/$runtimeName") {
        throw "Unexpected Runtime asset: $($sources["$managed$runtimeName"])"
    }
    if ($consoleHost) {
        Assert-FileHash "$Folder/$($managed)SharedOffScreen.dll" (Get-FileHash $env:CefSharedOffScreen).Hash
        $sources["$($managed)SharedOffScreen.dll"] = 'application'
    }
    $sources["$($managed)CefSharp.BrowserSubprocess.Core.dll"] = "$native/selfhost/CefSharp.BrowserSubprocess.Core.dll"
    $tools = [IO.Path]::GetFullPath("$Cache/$native")
    foreach ($file in Get-ChildItem "$tools/subprocess" -File -Recurse) {
        $path = [IO.Path]::GetRelativePath($tools, $file.FullName).Replace('\', '/')
        $sources[$path] = "$native/$path"
    }
    if ($Release) {
        $sources["$Name.exe"] = "$native/bootstrap/bootstrapc.exe"
        $iconOptions = @(if ($Component -eq 'Wpf') { "$workspace/application.ico" })
        $templateHash = & python -B "$repoRoot/tests/Packaging/launcher.py" "$tools/bootstrap/bootstrapc.exe" "$Folder/$Name.exe" "$Folder/managed/$Name.dll" @iconOptions
        if ($LASTEXITCODE) { throw "Launcher verification failed for $Name." }
        if ($Component -eq 'Wpf') {
            & python -B "$repoRoot/tests/Packaging/test_launcher.py" $tools "$Folder/managed/$Name.dll" @iconOptions
            if ($LASTEXITCODE) { throw 'Launcher resource tests failed.' }
        }
        $sources["$Name.dll"] = "$native/bootstrap/Bootstrap.dll"
        $sources['chrome_elf.dll'] = "$native/subprocess/chrome_elf.dll"
        if ((Get-Content "$Folder/$Name.exe.cef" -Raw).Trim() -ne 'subprocess') { throw 'Wrong deployment manifest.' }
        $sources["$Name.exe.cef"] = 'application'
    } else { $sources["$Name.exe"] = 'application' }
    foreach ($suffix in '.dll', '.runtimeconfig.json', '.deps.json', '.pdb') { $sources["$managed$Name$suffix"] = 'application' }
    $sources["$($managed)zh-CN/$Name.resources.dll"] = 'application'
    $sources['Content.txt'] = 'application'
    $sources['plugins/FrozenPlugin.dll'] = 'application'
    Assert-FileHash "$Folder/plugins/FrozenPlugin.dll" (Get-FileHash "$workspace/plugins/FrozenPlugin.dll").Hash
    $files = @(Get-ChildItem -LiteralPath $Folder -File -Recurse | ForEach-Object {
        $path = [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\', '/')
        if (!$sources.Contains($path)) { throw "Unexpected asset $path in $Folder." }
        $hash = (Get-FileHash $_.FullName).Hash
        $record = @{ path = $path; source = $sources[$path]; sha256 = $hash; attributes = $_.Attributes.ToString() }
        if ($Release -and $path -eq "$Name.exe") { $record.templateSha256 = $templateHash }
        elseif ($sources[$path] -ne 'application') { Assert-FileHash "$Cache/$($sources[$path])" $hash }
        $record
    })
    foreach ($path in @("$managed$Name.dll", "$Name.exe", "$Name.dll") | Select-Object -Unique) {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead("$Folder/$path"))
        try {
            if ($pe.HasMetadata -ne ($path -eq "$managed$Name.dll")) { throw "Unexpected PE type for $path." }
        } finally { $pe.Dispose() }
    }
    if (Compare-Object @($sources.Keys) $files.path) { throw "Missing assets in $Folder." }
    $helper = Get-Content "$Folder/subprocess/Backend.Subprocess.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $names = @($helper.targets[$helper.runtimeTarget.name].Values | ForEach-Object { $_.runtime.Keys } |
        ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object -Unique)
    if (Compare-Object @('Backend.Cef','Backend.Cef.Interop','Backend.Platform','Backend.Ipc','Backend.Renderer','Backend.Subprocess') $names) {
        throw "Unexpected helper dependency graph $names"
    }
    $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead("$Folder/subprocess/Backend.Subprocess.exe"))
    try {
        if ($reader.PEHeaders.PEHeader.Subsystem -ne 'WindowsGui') { throw 'The helper must be a GUI executable.' }
    } finally { $reader.Dispose() }
    return $files
}

$reports = foreach ($entryName in $entries) {
    $consoleHost = $entryName -eq 'Console'
    $component = if ($consoleHost) { 'OffScreen' } else { $entryName }
    $tfm = if ($consoleHost) { 'net8.0' } else { 'net8.0-windows7.0' }
    $outputTfm = if ($consoleHost) { 'net8.0' } else { 'net8.0-windows' }
    if ($component -eq 'WinForms') {
        $renamed = Join-Path $workspace 'Renamed Desktop.csproj'
        Move-Item -LiteralPath $project -Destination $renamed
        $project = $renamed
    }
    $consumer = Join-Path $run $entryName
    $cache = "$consumer/cache"
    $properties = @("-p:RuntimeIdentifier=$Rid", "-p:CefSharpPInvokePackageVersion=$version", "-p:CefSharpComponent=$component",
        "-p:BaseIntermediateOutputPath=$consumer/obj/", "-p:BaseOutputPath=$consumer/bin/")
    if ($consoleHost) { $properties += "-p:ConsoleOffScreen=true" }
    Invoke-Dotnet restore $project --packages $cache --configfile $config --source $feed @properties | Out-Host
    $assets = Get-Content "$consumer/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($component -eq 'OffScreen') {
        foreach ($unsupported in 'PublishSingleFile', 'SelfContained', 'PublishTrimmed', 'PublishAot') {
            $output = & dotnet publish $project --no-restore -c Release @properties "-p:$unsupported=true" 2>&1
            $output | Set-Content "$consumer/$unsupported.log"
            if (!$LASTEXITCODE -or !($output -match 'CSPINVOKE003')) { throw "Missing $unsupported diagnostic." }
        }
    }
    foreach ($configuration in 'Debug', 'Release') {
        $release = $configuration -eq 'Release'
        $name = if ($component -eq 'OffScreen') { 'PackageConsumer' } else { "Test.$component" }
        $publish = Join-Path $workspace "$entryName/浏览器 发布"
        $folder = if ($release) { $publish } else { Join-Path $consumer "bin/Debug/$outputTfm/$Rid" }
        $work = (New-Item -ItemType Directory -Path "$consumer/$configuration 工作").FullName
        $options = $properties + @("-p:AssemblyName=$name", '--no-restore', '-c', $configuration)
        if ($release) {
            if ($component -eq 'Wpf') {
                & python -B "$repoRoot/tests/Packaging/launcher.py" --fixture "$workspace/application.ico"
                if ($LASTEXITCODE) { throw 'Icon fixture failed.' }
                $options += @('-p:ApplicationIcon=application.ico', '-p:AssemblyTitle=星河工作台', '-p:Product=星河办公套件',
                    '-p:Company=星河软件', '-p:FileVersion=2.5.1.0', '-p:InformationalVersion=2.5.1-preview.3')
            }
            Invoke-Dotnet publish $project -o $publish @options | Out-Host
            $buildFolder = "$consumer/bin/Release/$outputTfm/$Rid"
            foreach ($asset in 'Content.txt', 'plugins/FrozenPlugin.dll') {
                Assert-FileHash "$buildFolder/$asset" (Get-FileHash "$workspace/$asset").Hash
                if (Test-Path -LiteralPath "$buildFolder/managed/$asset") {
                    throw "Duplicate application content in managed/$asset."
                }
            }
            $built = "$buildFolder/$name.exe"
            Assert-FileHash "$publish/$name.exe" (Get-FileHash $built).Hash
            if ($component -eq 'Wpf') {
                $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($built)
                if ($info.FileDescription -cne '星河工作台' -or $info.ProductName -cne '星河办公套件' -or
                    $info.FileVersion -ne '2.5.1.0' -or !$info.ProductVersion.StartsWith('2.5.1-preview.3')) {
                    throw "Unexpected application version information in $built."
                }
                # Exercise a stale publish destination without changing its size or timestamp.
                $destination = "$publish/$name.exe"
                $stamp = [IO.File]::GetLastWriteTimeUtc($destination)
                $bytes = [IO.File]::ReadAllBytes($destination)
                $bytes[0] = 0
                [IO.File]::WriteAllBytes($destination, $bytes)
                [IO.File]::SetLastWriteTimeUtc($destination, $stamp)
            }
            Invoke-Dotnet publish $project -o $publish --no-build @options | Out-Host
            Assert-FileHash "$publish/$name.exe" (Get-FileHash $built).Hash
        } else { Invoke-Dotnet build $project @options | Out-Host }
        $manifest = @(Assert-Layout $folder $name $release $component $cache $assets)
        $stdout = "$work/browser.json"
        $stderr = "$work/browser.log"
        $environment = @{ CONSUMER_WORK = $work }
        $server = $null
        $browser = $null
        try {
            if ($consoleHost) {
                $pages = Join-Path $repoRoot 'tests/Integration/BrowserLifecycle'
                $server = Start-Process python -WindowStyle Hidden -PassThru -ArgumentList @('-u',"`"$pages/fixture_server.py`"","`"$pages/fixture`"") `
                    -RedirectStandardOutput "$work/http.log" -RedirectStandardError "$work/http-errors.log"
                $timer = [Diagnostics.Stopwatch]::StartNew()
                do {
                    $port = [regex]::Match((Get-Content -LiteralPath "$work/http.log" -Raw) ?? '', 'port (\d+)').Groups[1].Value
                    if ($server.HasExited -or (!$port -and $timer.Elapsed.TotalSeconds -ge 30)) {
                        $reason = if ($server.HasExited) { "exit $($server.ExitCode)" } else { "timeout" }
                        $details = Get-Content -LiteralPath "$work/http-errors.log" -Tail 12
                        throw "Loopback server startup failed ($reason) in $work. $details"
                    }
                    if (!$port) { Start-Sleep -Milliseconds 100 }
                } until ($port)
                $environment.CONSUMER_URL = "http://127.0.0.1:$port/index.html"
            }
            $browser = Start-Process -FilePath "$folder/$name.exe" -WorkingDirectory $work -PassThru -WindowStyle Hidden `
                -Environment $environment -ArgumentList '"中文 空格" "" -- x' -RedirectStandardOutput $stdout -RedirectStandardError $stderr
            if (!$browser.WaitForExit($(if ($consoleHost) { 120000 } else { 45000 }))) {
                Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $browser.Id } |
                    Select-Object ProcessId, ParentProcessId, ExecutablePath, CommandLine | ConvertTo-Json | Set-Content "$work/failure-tree.json"
                $browser.Kill($true)
                throw "Browser timeout. See $work."
            }
            if ($browser.ExitCode -ne 0) { throw "Browser failed. See $stderr. $(Get-Content $stderr -First 15)" }
            $process = Get-Content $stdout -Raw | ConvertFrom-Json -AsHashtable
            $process.exitCode = $browser.ExitCode
            $helper = if ($release) { "$name.exe" } else { 'subprocess/Backend.Subprocess.exe' }
            if (($release -and !$process.restrictedRenderer) -or $process.rendererPath -ne [IO.Path]::GetFullPath("$folder/$helper") -or
                $process.javascript -cne '页面 42' -or (Get-Process -Id $process.rendererPid -ErrorAction SilentlyContinue) -or
                (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($helper)) -ErrorAction SilentlyContinue | Where-Object Path -eq $process.rendererPath)) {
                throw "Incorrect renderer or failed shutdown. See $stdout."
            }
        } finally {
            if ($browser) { $browser.Dispose() }
            if ($server) {
                if (!$server.HasExited) { $server.Kill() }
                $server.Dispose()
            }
        }
        if ($process.is64BitProcess -ne ($Rid -ne 'win-x86') -or $process.getter -cne $baseline.cef.CefSharpVersion -or
            $process.library -ne [IO.Path]::GetFullPath("$folder/subprocess/libcef.dll") -or
            $process.baseDirectory.TrimEnd('\') -ne $folder -or ($process.arguments -join '|') -cne '中文 空格||--|x') {
            throw "Unexpected process report $stdout."
        }
        $managed = if ($release) { Join-Path $folder 'managed' } else { $folder }
        Assert-ProbeAssembly $process (Join-Path $managed $runtimeName) $contract.runtimeHashes[$Rid]
        $parts = if ($consoleHost) { @('Common') } else { @('Common', $component) }
        if ($consoleHost) {
            $dll = 'CefSharp.OffScreen.dll'
            $expected = "$cache/CefSharp.PInvoke.OffScreen/$version/lib/net8.0/$dll"
            Assert-ProbeAssembly $process (Join-Path $managed $dll) (Get-FileHash $expected).Hash
            if ($release) {
                & python -B "$PSScriptRoot/shared_offscreen.py" console $work $managed $Rid | Out-Host
                if ($LASTEXITCODE) { throw 'Packaged Windows console comparison failed.' }
            }
        }
        foreach ($part in $parts) {
            foreach ($asset in Get-OfficialImplementations $part) {
                Assert-ProbeAssembly $process (Join-Path $managed $asset.Name) $asset.Hash
            }
        }
        $report = [ordered]@{
            status = 'passed'; configuration = $configuration; commit = (git -C $repoRoot rev-parse HEAD)
            upstreamCommit = $versions.upstreamCommit; officialVersion = $versions.officialVersion
            packageVersion = $version; rid = $Rid; framework = $tfm; os = [Environment]::OSVersion.VersionString
            directPackage = "CefSharp.PInvoke.$component"; restoreTarget = "$tfm/$Rid"
            restoreGraph = @($assets.libraries.Keys | Sort-Object); selectedRuntimeAsset = "runtimes/$Rid/lib/net8.0/$runtimeName"
            officialGetter = $baseline.cef.CefSharpVersion; publishedFiles = $manifest; process = $process
        }
        $report | ConvertTo-Json -Depth 10 | Set-Content "$work/publish-manifest.json"
        $report
    }
}
$reports | ConvertTo-Json -Depth 10 | Set-Content "$run/deployment-report.json"
if (!$Smoke) {
    & python -B "$repoRoot/tests/Packaging/verify_failures.py" $run $Rid "$workspace/OffScreen/浏览器 发布"
    if ($LASTEXITCODE) { throw "Deployment fault checks failed. See $run/failures." }
}
[IO.Directory]::Delete($workspace, $true)
$official = foreach ($package in $versions.packages) {
    if ($package.id -eq 'CefSharp.Common.NETCore' -or $package.id -like 'chromiumembeddedframework.runtime*') {
        Get-OfficialPackage $package.id
    }
}
& python -B "$repoRoot/tests/Packaging/verify_conflicts.py" $run $Rid $version --feed $feed @official
if ($LASTEXITCODE) { throw "Package conflict checks failed for $Rid." }
@{ status = 'passed'; packages = $contract.packages; consumers = $reports } |
    ConvertTo-Json -Depth 10 | Set-Content "$run/package-publish.json"
Write-Host "Package restore, publish and Runtime load checks passed. See $run/package-publish.json"
