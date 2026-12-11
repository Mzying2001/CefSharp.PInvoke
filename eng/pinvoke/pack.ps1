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

if (-not $IsWindows -or $Rid -ne 'win-x64') {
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
      <package pattern="Team.CefSharp.PInvoke.*" />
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
Initialize-WindowsBindings
Export-OfficialFiles 'CefSharp.Common' @{ 'LICENSE' = Join-Path $inputRoot 'LICENSE' }
Export-OfficialFiles 'CefSharp.Wpf' @{
    'lib/net462/CefSharp.Wpf.dll' = Join-Path $inputRoot 'CefSharp.Wpf.dll'
    'LICENSE' = Join-Path $inputRoot 'Wpf.LICENSE'
}
Assert-FileHash (Join-Path $inputRoot 'Wpf.LICENSE') (Get-FileHash -LiteralPath (Join-Path $inputRoot 'LICENSE')).Hash

$runtimeOutput = Join-Path $OutputRoot 'runtime'
$runtimeProperties = Get-RuntimeBuildProperties (Join-Path $OutputRoot 'runtime-build')
Invoke-Dotnet pack $runtimeProject -c $Configuration -o $feed @runtimeProperties
$compiledRuntime = Join-Path $OutputRoot "runtime-build/bin/CefSharp.Runtime/$($Configuration.ToLowerInvariant())"
New-Item -ItemType Directory -Path $runtimeOutput -Force | Out-Null
Get-ChildItem -LiteralPath $compiledRuntime -Filter '*.dll' | Copy-Item -Destination $runtimeOutput
$builtRuntime = Join-Path $runtimeOutput $runtimeName
Assert-RuntimeIdentity $builtRuntime
$version = Invoke-Dotnet msbuild $runtimeProject -nologo '-getProperty:Version'
$entry = Join-Path $repoRoot 'packaging/Wpf/Wpf.Package.csproj'
$properties = @("-p:CefSharpPInvokePackageVersion=$version", "-p:CefSharpRuntimeInputs=$inputRoot", "-p:BaseIntermediateOutputPath=$OutputRoot/wpf-obj/")
Invoke-Dotnet restore $entry --packages "$OutputRoot/pack-cache" --configfile $nugetConfig @properties
Invoke-Dotnet pack $entry --no-build -c $Configuration -o $feed @properties
Write-Host "Draft packages: $feed"
