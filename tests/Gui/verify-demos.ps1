param([Parameter(Mandatory)][string] $Rid, [Parameter(Mandatory)][string] $PackageFeed, [Parameter(Mandatory)][string] $PackageManifest)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../../eng/pinvoke/prepare-demo-packages.ps1" -Rid $Rid -PackageFeed $PackageFeed -PackageManifest $PackageManifest
foreach ($control in 'WinForms', 'Wpf') {
    $project = "demos/$control"
    $output = "artifacts/demos/$Rid/verification/$control"
    foreach ($config in 'Debug', 'Release') {
        & dotnet build $project -c $config "-p:RuntimeIdentifier=$Rid" "-p:BaseOutputPath=$PWD/$output/"
        if ($LASTEXITCODE) { throw "$control $config failed." }
        & pwsh -File "$PSScriptRoot/verify-demo-relaunch.ps1" -Executable "$output/$config/net8.0-windows/$Rid/${control}Demo.exe" -Iterations 1
        if ($LASTEXITCODE) { throw "$control $config relaunch failed." }
    }
    & dotnet publish $project -c Release "-p:RuntimeIdentifier=$Rid" -o "$output/publish"
    if ($LASTEXITCODE) { throw "$control publish failed." }
    & pwsh -File "$PSScriptRoot/verify-demo-relaunch.ps1" -Executable "$output/publish/${control}Demo.exe" -Iterations 1
    if ($LASTEXITCODE) { throw "$control publish relaunch failed." }
}
