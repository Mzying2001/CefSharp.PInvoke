#Requires -Version 7.0

[CmdletBinding()]
param(
    [string] $Rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [switch] $RefreshDemoPackages,
    [ValidateSet('Debug', 'Release')]
    [string] $DemoPackageConfiguration = 'Debug'
)

$ErrorActionPreference = 'Stop'

if (-not $IsWindows) {
    throw 'This launcher requires Windows and Visual Studio 2022.'
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw "Visual Studio Installer's vswhere.exe was not found at '$vswhere'."
}

$devenv = & $vswhere -latest -version '[17.14,18.0)' `
    -products Microsoft.VisualStudio.Product.Community Microsoft.VisualStudio.Product.Professional Microsoft.VisualStudio.Product.Enterprise `
    -find 'Common7\IDE\devenv.exe'
if ($LASTEXITCODE -ne 0 -or -not $devenv) {
    throw 'Visual Studio 2022 17.14 or later is required to open CefSharp.PInvoke.slnx.'
}

$repo = $PSScriptRoot
. "$repo/eng/pinvoke/runtime-inputs.ps1"

$bindings = Join-Path $repo "artifacts/$Rid/generated"
if (-not (Test-Path -LiteralPath (Join-Path $bindings 'Bindings.g.cs') -PathType Leaf)) {
    Initialize-WindowsBindings $Rid
}

$requiredRuntimeInputs = 'CefSharp.dll', 'CefSharp.Core.dll', 'CefSharp.snk'
$missingRuntimeInputs = $requiredRuntimeInputs | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $inputRoot $_) -PathType Leaf)
}
if ($missingRuntimeInputs) {
    Initialize-RuntimeInputs
}

foreach ($control in 'Wpf', 'WinForms', 'OffScreen') {
    Export-OfficialFiles "CefSharp.$control.NETCore" @{
        "ref/net6.0-windows7.0/CefSharp.$control.dll" = Join-Path $inputRoot "CefSharp.$control.dll"
    }
}

& "$repo/eng/pinvoke/prepare-demo-packages.ps1" -Rid $Rid -Refresh:$RefreshDemoPackages -Configuration $DemoPackageConfiguration

$startInfo = [System.Diagnostics.ProcessStartInfo]::new()
# Keep the project SDK on PATH while ServiceHub selects Visual Studio's private runtime.
foreach ($key in 'DOTNET_ROOT', 'DOTNET_ROOT_X64', 'DOTNET_ROOT_X86', 'DOTNET_ROOT(x86)') {
    $null = $startInfo.Environment.Remove($key)
}
$startInfo.FileName = $devenv
$startInfo.WorkingDirectory = $repo
$startInfo.ArgumentList.Add((Join-Path $repo 'CefSharp.PInvoke.slnx'))
$startInfo.Environment['CefRid'] = $Rid
$startInfo.Environment['CefBindings'] = $bindings
$startInfo.Environment['CefSharpRuntimeInputs'] = $inputRoot
$process = [System.Diagnostics.Process]::Start($startInfo)
$process.Dispose()
