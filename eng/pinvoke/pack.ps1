[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Rid,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [string] $OutputRoot,

    [string] $CandidateVersion,

    [switch] $Product,

    [switch] $Core
)

. "$PSScriptRoot/target.ps1"
Assert-CefTarget $Rid

if ($Product -and ($Core -or $CandidateVersion)) {
    throw 'Use -Product alone to stage the locked product version.'
}
if ($Core) {
    $python = if ($IsWindows) { 'python' } else { 'python3' }
    $arguments = @($Rid, '--configuration', $Configuration, '--pack-core')
    if ($OutputRoot) {
        $arguments += @('--pack-output', $OutputRoot)
    }
    & $python "$PSScriptRoot/../../tools/AbiProbe/verify.py" @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Core packaging failed for $Rid (exit code $LASTEXITCODE)."
    }
    return
}

. "$PSScriptRoot/runtime-inputs.ps1"
$productVersion = Get-PInvokeVersion
$versionBase = $productVersion.Split('-')[0]
if ($Product -or $CandidateVersion) {
    if (!$OutputRoot -or $Rid -ne [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier) {
        throw 'Package staging requires an explicit output root and matching host.'
    }
    $OutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
    if (Test-Path $OutputRoot) { throw "Choose an unused output root: $OutputRoot" }
    if ($Product) { $CandidateVersion = $productVersion }
    elseif ($CandidateVersion -cnotmatch ('^' + [regex]::Escape($versionBase) + '-candidate\.[a-z0-9.-]+$')) {
        throw "Expected a unique $versionBase-candidate.* version."
    }
    if (!$IsWindows) {
        & python3 -B "$PSScriptRoot/candidate.py" stage $Rid $CandidateVersion $Configuration $OutputRoot
        if ($LASTEXITCODE) { throw "$Rid candidate packaging failed." }
        return
    }
}

if ($Rid -ne 'win-x64') {
    throw 'Specify -Product or -CandidateVersion with -OutputRoot to stage native inputs.'
}

if (-not $IsWindows) {
    throw "$Rid packaging requires Windows x64 with the .NET 8 SDK."
}

if (-not $OutputRoot) {
    $OutputRoot = Join-Path $runtimeArtifacts "$Rid/pack/$([guid]::NewGuid().ToString('N'))"
}
$OutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
$feed = Join-Path $OutputRoot 'feed'
New-Item -ItemType Directory -Path $feed -Force | Out-Null
$nugetConfig = Join-Path $OutputRoot 'NuGet.Config'
@'
<configuration>
  <packageSources>
    <clear />
    <add key="local-feed" value="./feed" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local-feed">
      <package pattern="CefSharp.PInvoke.*" />
    </packageSource>
  </packageSourceMapping>
  <fallbackPackageFolders>
    <clear />
  </fallbackPackageFolders>
</configuration>
'@ | Set-Content -LiteralPath $nugetConfig -Encoding utf8

Initialize-RuntimeInputs
Initialize-WindowsBindings $Rid
$facadeRoot = Join-Path $inputRoot 'implementations'
New-Item -ItemType Directory -Force -Path $facadeRoot | Out-Null
Export-OfficialImplementations $facadeRoot @('Common', 'Wpf', 'WinForms', 'OffScreen')
Export-OfficialFiles 'CefSharp.Common.NETCore' @{ 'LICENSE' = Join-Path $facadeRoot 'LICENSE' }
foreach ($component in 'Wpf', 'WinForms', 'OffScreen') {
    Export-OfficialFiles "CefSharp.$component.NETCore" @{
        "ref/net6.0-windows7.0/CefSharp.$component.dll" = Join-Path $inputRoot "CefSharp.$component.dll"
        'LICENSE' = Join-Path $facadeRoot "$component.LICENSE"
    }
    Assert-FileHash (Join-Path $facadeRoot "$component.LICENSE") (Get-FileHash -LiteralPath "$facadeRoot/LICENSE").Hash
}

foreach ($name in 'CefSharp', 'CefSharp.Core', 'CefSharp.Wpf', 'CefSharp.WinForms', 'CefSharp.OffScreen') {
    $identity = [Reflection.AssemblyName]::GetAssemblyName("$facadeRoot/$name.dll").FullName
    $expected = "$name, Version=$($versions.officialVersion).0, Culture=neutral, PublicKeyToken=40c4b6fc221f4138"
    if ($identity -cne $expected) { throw "Expected $expected, got $identity." }
}

$bridgeProperties = Get-RuntimeBuildProperties "$OutputRoot/selfhost-build" $Rid
Invoke-Dotnet build (Join-Path $repoRoot 'src/Backend.SelfHost') -c $Configuration -o "$OutputRoot/selfhost" @bridgeProperties
$payload = Join-Path $OutputRoot 'subprocess'
if (Test-Path -LiteralPath $payload) { throw "Use a fresh output root to avoid mixing helper versions: $OutputRoot" }
$bindings = Join-Path $repoRoot "artifacts/$Rid/generated"
Invoke-Dotnet publish (Join-Path $repoRoot 'src/Backend.Subprocess') -c $Configuration -o $payload --artifacts-path "$OutputRoot/helper-build" "-p:CefRid=$Rid" "-p:CefBindings=$bindings"
$cef = Get-LockedPackage "chromiumembeddedframework.runtime.$Rid"
$files = @{ 'LICENSE.txt' = Join-Path $payload 'CEF-LICENSE.txt' }
foreach ($asset in $cef.ridAssets[$Rid].Keys) {
    $path = $asset -replace "^(runtimes/$Rid/native|CEF/$Rid)/", ''
    if ($path -eq $asset) { throw "Unknown CEF asset: $asset" }
    $files[$asset] = Join-Path $payload $path
    New-Item -ItemType Directory -Path (Split-Path $files[$asset]) -Force | Out-Null
}
Export-OfficialFiles $cef.id $files
Copy-Item -LiteralPath "$facadeRoot/LICENSE" -Destination "$payload/CefSharp-LICENSE.txt"
& python -B "$PSScriptRoot/package_inputs.py" $payload $Rid
if ($LASTEXITCODE -ne 0) { throw 'CEF distribution or notice validation failed.' }

$distribution = $versions.cef.distributions[$Rid]
$cefRoot = Join-Path $repoRoot "artifacts/cef-cache/$($distribution.sha256)/$($distribution.fileName.Replace('.tar.bz2',''))"
$bootstrap = Join-Path $OutputRoot 'bootstrap'
Invoke-Dotnet publish (Join-Path $repoRoot 'packaging/Windows/Launcher') -c $Configuration -o "$OutputRoot/launcher" --artifacts-path "$OutputRoot/launcher-build"
& pwsh -NoProfile -File "$repoRoot/packaging/Windows/build-bootstrap.ps1" $bootstrap $cefRoot $Rid
if ($LASTEXITCODE) { throw 'CEF sandbox build failed.' }
foreach ($file in 'bootstrap.exe','bootstrapc.exe') {
    Assert-FileHash "$cefRoot/Release/$file" $distribution.bootstrapSha256[$file]
    Copy-Item "$cefRoot/Release/$file" $bootstrap
    $distribution.bootstrapSha256[$file] | Set-Content -LiteralPath "$bootstrap/$file.sha256" -Encoding ascii
}

if ($CandidateVersion) {
    $entry = Join-Path $repoRoot 'packaging/Windows/Facade.Package.csproj'
    $properties = @("-p:CefSharpPInvokePackageVersion=$CandidateVersion", "-p:CefSharpRuntimeInputs=$inputRoot",
        "-p:CefPackageRoot=$OutputRoot", '-p:CefSharpComponent=Native.win-x64', "-p:BaseIntermediateOutputPath=$OutputRoot/native-obj/")
    Invoke-Dotnet restore $entry --packages "$OutputRoot/pack-cache" --configfile $nugetConfig @properties
    Invoke-Dotnet pack $entry --no-build -c $Configuration -o $feed @properties
    & python -B "$PSScriptRoot/candidate.py" stage $Rid $CandidateVersion $Configuration $OutputRoot
    if ($LASTEXITCODE) { throw "$Rid candidate packaging failed." }
    return
}

$guard = Join-Path $OutputRoot 'guard'
Invoke-Dotnet publish (Join-Path $repoRoot 'packaging/PackageGuard') -c $Configuration -o $guard --artifacts-path "$OutputRoot/guard-build" '-p:DebugType=embedded'
$runtimeOutput = Join-Path $OutputRoot 'runtime'
$runtimeProperties = Get-RuntimeBuildProperties (Join-Path $OutputRoot 'runtime-build') $Rid
$version = "$versionBase-windows.$([guid]::NewGuid().ToString('N'))"
if ($Configuration -eq 'Debug') {
    # The Runtime package ships assemblies without separate PDB files.
    $runtimeProperties += '-p:DebugType=embedded'
}
$reference = "$OutputRoot/runtime-build/obj/CefSharp.Runtime/$($Configuration.ToLowerInvariant())/ref"
Invoke-Dotnet pack $runtimeProject -c $Configuration -o $feed @runtimeProperties "-p:PackageVersion=$version" "-p:CefRuntimeReference=$reference"
$compiledRuntime = Join-Path $OutputRoot "runtime-build/bin/CefSharp.Runtime/$($Configuration.ToLowerInvariant())"
New-Item -ItemType Directory -Path $runtimeOutput -Force | Out-Null
Get-ChildItem -LiteralPath $compiledRuntime -Filter '*.dll' | Copy-Item -Destination $runtimeOutput
Copy-Item -LiteralPath "$compiledRuntime/CefSharp.Core.Runtime.xml", "$compiledRuntime/Backend.Cef.xml" -Destination $runtimeOutput
$builtRuntime = Join-Path $runtimeOutput $runtimeName
Assert-RuntimeIdentity $builtRuntime
Assert-RuntimeIdentity "$reference/$runtimeName"
New-Item -ItemType Directory -Path "$OutputRoot/reference" | Out-Null
Copy-Item "$reference/$runtimeName" "$OutputRoot/reference"
$entry = Join-Path $repoRoot 'packaging/Windows/Facade.Package.csproj'
foreach ($component in 'Native.win-x64', 'Common', 'Wpf', 'WinForms', 'OffScreen') {
    $properties = @("-p:CefSharpPInvokePackageVersion=$version", "-p:CefSharpRuntimeInputs=$inputRoot", "-p:CefPackageRoot=$OutputRoot",
        "-p:CefSharpComponent=$component", "-p:BaseIntermediateOutputPath=$OutputRoot/$component-obj/")
    Invoke-Dotnet restore $entry --packages "$OutputRoot/pack-cache" --configfile $nugetConfig @properties
    Invoke-Dotnet pack $entry --no-build -c $Configuration -o $feed @properties
}
& python -B "$PSScriptRoot/package_contract.py" $feed $Rid $version
if ($LASTEXITCODE -ne 0) { throw 'Finished package contract validation failed.' }
Write-Host "Windows packages: $feed"
