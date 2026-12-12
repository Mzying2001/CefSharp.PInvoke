#Requires -Version 7.0

[CmdletBinding()]
param()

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
$bindings = Join-Path $repo 'artifacts/win-x64/generated'
if (-not (Test-Path -LiteralPath (Join-Path $bindings 'Bindings.g.cs') -PathType Leaf)) {
    . "$repo/eng/pinvoke/runtime-inputs.ps1"
    Initialize-WindowsBindings
}

$startInfo = [System.Diagnostics.ProcessStartInfo]::new()
$startInfo.FileName = $devenv
$startInfo.WorkingDirectory = $repo
$startInfo.ArgumentList.Add((Join-Path $repo 'CefSharp.PInvoke.slnx'))
$startInfo.Environment['CefRid'] = 'win-x64'
$startInfo.Environment['CefBindings'] = $bindings
$process = [System.Diagnostics.Process]::Start($startInfo)
$process.Dispose()
