[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64')]
    [string] $Rid,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [string] $OutputRoot,

    [switch] $Core
)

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

if ($Rid -in 'linux-x64', 'osx-arm64') {
    $options = @($Rid, '--configuration', $Configuration)
    if ($OutputRoot) { $options += @('--output', $OutputRoot) }
    & python3 -B "$PSScriptRoot/pack_portable.py" @options
    if ($LASTEXITCODE -ne 0) { throw "Portable packaging failed for $Rid." }
    return
}

if (-not $IsWindows) {
    throw "$Rid packaging requires Windows and the .NET Framework 4.6.2 Developer Pack."
}

. "$PSScriptRoot/runtime-inputs.ps1"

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
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local-feed">
      <package pattern="CefSharp.PInvoke.*" />
      <package pattern="System.Runtime.InteropServices.RuntimeInformation" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
  <fallbackPackageFolders>
    <clear />
  </fallbackPackageFolders>
</configuration>
'@ | Set-Content -LiteralPath $nugetConfig -Encoding utf8

Initialize-RuntimeInputs
Copy-Item -LiteralPath (Get-OfficialPackage 'System.Runtime.InteropServices.RuntimeInformation') -Destination $feed -Force
Initialize-WindowsBindings
Export-OfficialFiles 'CefSharp.Common' @{ 'LICENSE' = Join-Path $inputRoot 'LICENSE' }
foreach ($component in 'Wpf', 'WinForms', 'OffScreen') {
    $dll = "CefSharp.$component.dll"
    Export-OfficialFiles "CefSharp.$component" @{
        "lib/net462/$dll" = Join-Path $inputRoot $dll
        'LICENSE' = Join-Path $inputRoot "$component.LICENSE"
    }
    Assert-FileHash (Join-Path $inputRoot "$component.LICENSE") (Get-FileHash -LiteralPath "$inputRoot/LICENSE").Hash
}

foreach ($name in 'CefSharp', 'CefSharp.Core', 'CefSharp.Wpf', 'CefSharp.WinForms', 'CefSharp.OffScreen') {
    $identity = [Reflection.AssemblyName]::GetAssemblyName("$inputRoot/$name.dll").FullName
    $expected = "$name, Version=$($versions.officialVersion).0, Culture=neutral, PublicKeyToken=40c4b6fc221f4138"
    if ($identity -cne $expected) { throw "Expected $expected, got $identity." }
}

$payload = Join-Path $OutputRoot 'subprocess'
if (Test-Path -LiteralPath $payload) { throw "Use a fresh output root to avoid mixing helper versions: $OutputRoot" }
$bindings = Join-Path $repoRoot 'artifacts/win-x64/generated'
Invoke-Dotnet publish (Join-Path $repoRoot 'src/Backend.Subprocess') -c $Configuration -o $payload --artifacts-path "$OutputRoot/helper-build" "-p:CefRid=$Rid" "-p:CefBindings=$bindings"
$cef = Get-LockedPackage 'chromiumembeddedframework.runtime.win-x64'
$files = @{ 'LICENSE.txt' = Join-Path $payload 'CEF-LICENSE.txt' }
foreach ($asset in $cef.winX64Assets.Keys) {
    $path = $asset -replace '^(runtimes/win-x64/native|CEF/win-x64)/', ''
    if ($path -eq $asset) { throw "Unknown CEF asset: $asset" }
    $files[$asset] = Join-Path $payload $path
    New-Item -ItemType Directory -Path (Split-Path $files[$asset]) -Force | Out-Null
}
Export-OfficialFiles $cef.id $files
Copy-Item -LiteralPath "$inputRoot/LICENSE" -Destination "$payload/CefSharp-LICENSE.txt"
& python -B "$PSScriptRoot/package_inputs.py" $payload
if ($LASTEXITCODE -ne 0) { throw 'CEF distribution or notice validation failed.' }

$distribution = $versions.cef.distributions[$Rid]
$cefRoot = Join-Path $repoRoot "artifacts/cef-cache/$($distribution.sha256)/$($distribution.fileName.Replace('.tar.bz2',''))"
$bootstrap = Join-Path $OutputRoot 'bootstrap'
& pwsh -NoProfile -File "$repoRoot/packaging/Windows/build-bootstrap.ps1" $bootstrap $cefRoot
if ($LASTEXITCODE) { throw 'CEF sandbox build failed.' }
# The .NET Framework CLR cannot reliably unwind exceptions under a CET-compatible entry.
# Keep the locked upstream distribution intact. Only unsigned net462 launchers are adapted.
$launchers = foreach ($file in 'bootstrap.exe','bootstrapc.exe') {
    Assert-FileHash "$cefRoot/Release/$file" $distribution.bootstrapSha256[$file]
    $image = [IO.File]::ReadAllBytes("$cefRoot/Release/$file")
    $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($image, $false))
    try {
        $flags = @($reader.ReadDebugDirectory() | Where-Object { [int]$_.Type -eq 20 })
        if ($reader.PEHeaders.PEHeader.CertificateTableDirectory.Size -ne 0 -or
            $flags.Count -ne 1 -or $flags[0].DataSize -ne 4 -or
            [BitConverter]::ToUInt32($image, $flags[0].DataPointer) -ne 1) {
            throw "Expected the locked unsigned launcher with only IMAGE_DLLCHARACTERISTICS_EX_CET_COMPAT: $file"
        }
        $offset = $flags[0].DataPointer
        $image[$offset] = 0
        [IO.File]::WriteAllBytes("$bootstrap/$file", $image)
        @{ file = $file; original = $distribution.bootstrapSha256[$file]; offset = $offset
           operation = 'net462 CET compatibility'; sha256 = (Get-FileHash "$bootstrap/$file").Hash }
    }
    finally { $reader.Dispose() }
}
$launchers | ConvertTo-Json | Set-Content "$OutputRoot/launcher-origin.json" -Encoding utf8

$guard = Join-Path $OutputRoot 'guard'
Invoke-Dotnet publish (Join-Path $repoRoot 'packaging/PackageGuard') -c $Configuration -o $guard --artifacts-path "$OutputRoot/guard-build" '-p:DebugType=embedded'
$runtimeOutput = Join-Path $OutputRoot 'runtime'
$runtimeProperties = Get-RuntimeBuildProperties (Join-Path $OutputRoot 'runtime-build')
Invoke-Dotnet pack $runtimeProject -c $Configuration -o $feed @runtimeProperties "-p:WindowsCefPayload=$payload" "-p:CefPackageGuard=$guard"
$compiledRuntime = Join-Path $OutputRoot "runtime-build/bin/CefSharp.Runtime/$($Configuration.ToLowerInvariant())"
New-Item -ItemType Directory -Path $runtimeOutput -Force | Out-Null
Get-ChildItem -LiteralPath $compiledRuntime -Filter '*.dll' | Copy-Item -Destination $runtimeOutput
Copy-Item -LiteralPath "$compiledRuntime/CefSharp.Core.Runtime.xml", "$compiledRuntime/Backend.Cef.xml" -Destination $runtimeOutput
$builtRuntime = Join-Path $runtimeOutput $runtimeName
Assert-RuntimeIdentity $builtRuntime
$version = Invoke-Dotnet msbuild $runtimeProject -nologo '-getProperty:Version'
$entry = Join-Path $repoRoot 'packaging/Windows/Facade.Package.csproj'
foreach ($component in 'Common', 'Wpf', 'WinForms', 'OffScreen') {
    $properties = @("-p:CefSharpPInvokePackageVersion=$version", "-p:CefSharpRuntimeInputs=$inputRoot",
        "-p:CefSharpComponent=$component", "-p:BaseIntermediateOutputPath=$OutputRoot/$component-obj/")
    Invoke-Dotnet restore $entry --packages "$OutputRoot/pack-cache" --configfile $nugetConfig @properties
    Invoke-Dotnet pack $entry --no-build -c $Configuration -o $feed @properties
}
& python -B "$PSScriptRoot/package_contract.py" $feed $Rid $version
if ($LASTEXITCODE -ne 0) { throw 'Finished package contract validation failed.' }
Write-Host "Windows packages: $feed"
