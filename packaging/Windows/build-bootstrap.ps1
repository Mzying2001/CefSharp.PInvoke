param([string] $Output, [string] $Cef, [Parameter(Mandatory)][string] $Rid)
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$arch = $Rid.Split('-')[1]
$hostArch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
$component = if ($arch -eq 'arm64') { 'ARM64' } else { 'x86.x64' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.$component -property installationPath
if (!$vs) { throw "The Windows host requires the Visual C++ $arch tools." }
New-Item -ItemType Directory -Path $Output -Force | Out-Null
& python -B "$PSScriptRoot\..\..\src\Backend.Renderer\Native\embed.py" "$Output\Scripts.h"
if ($LASTEXITCODE) { throw 'Failed to embed renderer scripts.' }
Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments "-arch=$arch -host_arch=$hostArch" | Out-Null
$root = Split-Path (Get-Command dotnet.exe).Source
$native = Join-Path $root "packs/Microsoft.NETCore.App.Host.$Rid/8.0.34/runtimes/$Rid/native"
$compiler = @("/I$native")
$linker = @("$native/libnethost.lib", 'advapi32.lib')
& cl.exe @compiler /nologo /std:c++17 /O2 /EHsc /MT /LD "/I$Cef" "/I$Output" "/Fo$Output/" "$PSScriptRoot\Bootstrap.cpp" "$PSScriptRoot\..\..\src\Backend.Renderer\Native\Renderer.cpp" /link @linker "/IMPLIB:$Output\Bootstrap.lib" "/OUT:$Output\Bootstrap.dll" shell32.lib delayimp.lib /DELAYLOAD:libcef.dll "$Cef\Release\libcef.lib"
if ($LASTEXITCODE) { throw 'Failed to compile the sandbox entry.' }

$machine = @{ x86 = 0x014c; x64 = 0x8664; arm64 = 0xaa64 }[$arch]
foreach ($file in "$Output/Bootstrap.dll", "$Cef/Release/bootstrap.exe", "$Cef/Release/bootstrapc.exe", "$Cef/Release/chrome_elf.dll") {
    $reader = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($file))
    try {
        if ([int]$reader.PEHeaders.CoffHeader.Machine -ne $machine) { throw "Wrong architecture for $Rid in $file" }
    }
    finally { $reader.Dispose() }
}
