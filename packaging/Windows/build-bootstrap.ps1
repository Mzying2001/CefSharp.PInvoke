param([string] $Output, [string] $Cef, [string] $ManagedHost)
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'The Windows host requires the Visual C++ x64 tools.' }
New-Item -ItemType Directory -Path $Output -Force | Out-Null
& python -B "$PSScriptRoot\..\..\src\Backend.Renderer\Native\embed.py" "$Output\Scripts.h"
if ($LASTEXITCODE) { throw 'Failed to embed renderer scripts.' }
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:library "/out:$Output\Backend.Entry.dll" "$PSScriptRoot\Entry.cs"
if ($LASTEXITCODE) { throw 'Failed to compile the managed entry.' }
Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$compiler = @()
$linker = @()
if ($ManagedHost) {
    $pack = Get-ChildItem "$env:ProgramFiles\dotnet\packs\Microsoft.NETCore.App.Host.win-x64" -Directory -Filter '8.*' |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $native = Join-Path $pack.FullName 'runtimes\win-x64\native'
    $compiler = @("/I$native", "/DNETCORE_HOST=L`"$ManagedHost`"")
    $linker = @("$native\libnethost.lib", 'advapi32.lib')
}
& cl.exe @compiler /nologo /std:c++17 /O2 /EHsc /MT /LD "/I$Cef" "/I$Output" "/Fo$Output/" "$PSScriptRoot\Bootstrap.cpp" "$PSScriptRoot\..\..\src\Backend.Renderer\Native\Renderer.cpp" /link @linker "/IMPLIB:$Output\Bootstrap.lib" "/OUT:$Output\Bootstrap.dll" mscoree.lib shell32.lib delayimp.lib /DELAYLOAD:libcef.dll "$Cef\Release\libcef.lib"
if ($LASTEXITCODE) { throw 'Failed to compile the sandbox entry.' }
