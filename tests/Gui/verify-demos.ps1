param([Parameter(Mandatory)][string] $Rid, [Parameter(Mandatory)][string] $PackageFeed, [Parameter(Mandatory)][string] $PackageManifest)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../../eng/pinvoke/prepare-demo-packages.ps1" -Rid $Rid -PackageFeed $PackageFeed -PackageManifest $PackageManifest
$root = "artifacts/demos/$Rid"
$settings = ([xml](Get-Content "$root/Packages.props" -Raw)).Project.PropertyGroup
$template = "$root/$($settings.DemoPackageGeneration)/packages/cefsharp.pinvoke.native.$Rid/$($settings.CefSharpPInvokePackageVersion)/tools/$Rid/bootstrap/bootstrap.exe"
function Test-DemoOutput([string] $Directory, [string] $Name, [string] $Configuration) {
    if ($Configuration -eq 'Debug') {
        $apphost = (Get-Item "$Directory/$Name.exe").VersionInfo
        $assembly = (Get-Item "$Directory/$Name.dll").VersionInfo
        if (!$apphost.FileVersion -or $apphost.FileVersion -ne $assembly.FileVersion) { throw "$Name apphost version mismatch." }
    }
    else {
        & python -B "$PSScriptRoot/../Packaging/launcher.py" $template "$Directory/$Name.exe" "$Directory/managed/$Name.dll"
        if ($LASTEXITCODE) { throw "$Name launcher verification failed." }
    }
    & pwsh -File "$PSScriptRoot/verify-demo-relaunch.ps1" -Executable "$Directory/$Name.exe" -Iterations 1
    if ($LASTEXITCODE) { throw "$Name relaunch failed." }
}
foreach ($control in 'WinForms', 'Wpf') {
    $project = "demos/$control"
    $output = "artifacts/demos/$Rid/verification/$control"
    foreach ($config in 'Debug', 'Release') {
        & dotnet build $project -c $config "-p:RuntimeIdentifier=$Rid" "-p:BaseOutputPath=$PWD/$output/"
        if ($LASTEXITCODE) { throw "$control $config failed." }
        Test-DemoOutput "$output/$config/net8.0-windows/$Rid" "${control}Demo" $config
    }
    & dotnet publish $project -c Release "-p:RuntimeIdentifier=$Rid" -o "$output/publish"
    if ($LASTEXITCODE) { throw "$control publish failed." }
    Test-DemoOutput "$output/publish" "${control}Demo" Release
}
