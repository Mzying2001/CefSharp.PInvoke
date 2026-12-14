param([string] $Output, [string] $Cef)
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'The Windows host requires the Visual C++ x64 tools.' }
New-Item -ItemType Directory -Path $Output -Force | Out-Null
& python -B "$PSScriptRoot\..\..\src\Backend.Renderer\Native\embed.py" "$Output\Scripts.h"
if ($LASTEXITCODE) { throw 'Failed to embed renderer scripts.' }
Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$root = Split-Path (Get-Command dotnet.exe).Source
$native = Join-Path $root 'packs/Microsoft.NETCore.App.Host.win-x64/8.0.34/runtimes/win-x64/native'
$compiler = @("/I$native")
$linker = @("$native/libnethost.lib", 'advapi32.lib')
& cl.exe @compiler /nologo /std:c++17 /O2 /EHsc /MT /LD "/I$Cef" "/I$Output" "/Fo$Output/" "$PSScriptRoot\Bootstrap.cpp" "$PSScriptRoot\..\..\src\Backend.Renderer\Native\Renderer.cpp" /link @linker "/IMPLIB:$Output\Bootstrap.lib" "/OUT:$Output\Bootstrap.dll" shell32.lib delayimp.lib /DELAYLOAD:libcef.dll "$Cef\Release\libcef.lib"
if ($LASTEXITCODE) { throw 'Failed to compile the sandbox entry.' }
