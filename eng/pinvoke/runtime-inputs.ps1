Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$runtimeArtifacts = Join-Path $repoRoot 'artifacts/runtime'
$inputRoot = Join-Path $runtimeArtifacts 'netcore'
$versions = Get-Content -LiteralPath "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$runtimeProject = Join-Path $repoRoot 'src/CefSharp.Runtime/CefSharp.Runtime.csproj'
$runtimeName = 'CefSharp.Core.Runtime.dll'

function Get-LockedAssets($Package, [string] $TargetRid) {
    $assets = @{} + $Package.sharedAssets
    foreach ($key in $Package.ridAssets.Keys) {
        if (!$TargetRid -or $key -eq $TargetRid) { $assets += $Package.ridAssets[$key] }
    }
    return $assets
}

function Get-SwitchPlugin([string] $TargetRid, [string] $Run) {
    if ($TargetRid -eq 'win-x64') { return "$repoRoot/tests/Switch/OfficialFixture/plugins/FrozenPlugin.dll" }
    $arch = $TargetRid.Split('-')[1]
    $project = "$repoRoot/tests/Switch/FrozenPlugin"
    Invoke-Dotnet build $project -c Release "-p:PlatformTarget=$arch" '-p:RestoreLockedMode=true' '-p:NuGetAudit=false' --artifacts-path "$Run/plugin-build" -o "$Run/plugin" | Out-Host
    return "$Run/plugin/FrozenPlugin.dll"
}

function Get-PInvokeVersion {
    $python = if ($IsWindows) { 'python' } else { 'python3' }
    $product = & $python -B "$PSScriptRoot/product_version.py"
    if ($LASTEXITCODE -or !$product) { throw 'Invalid PInvoke version lock.' }
    return $product
}

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE."
    }
}

function Assert-FileHash([string] $Path, [string] $Expected) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected) {
        throw "SHA256 mismatch for ${Path}. Expected $Expected, got $actual."
    }
}

function Save-LockedDownload([string] $Url, [string] $Destination, [string] $Expected) {
    if (-not (Test-Path -LiteralPath $Destination -PathType Leaf)) {
        $temporary = "$Destination.$([guid]::NewGuid().ToString('N')).tmp"
        try {
            Invoke-WebRequest -Uri $Url -OutFile $temporary
            Assert-FileHash $temporary $Expected
            Move-Item -LiteralPath $temporary -Destination $Destination -Force
        }
        finally {
            if (Test-Path -LiteralPath $temporary) {
                Remove-Item -LiteralPath $temporary
            }
        }
    }
    Assert-FileHash $Destination $Expected
}

function Get-LockedPackage([string] $Id) {
    $package = @($versions.packages + $versions.fixturePackages) | Where-Object id -eq $Id
    if (-not $package) {
        throw "Package $Id is missing from versions.lock.json."
    }
    return $package
}

function Get-OfficialPackage([string] $Id, [string] $ArchiveRoot) {
    $package = Get-LockedPackage $Id
    $lowerId = $Id.ToLowerInvariant()
    $fileName = "$lowerId.$($package.version).nupkg"
    if ($ArchiveRoot) {
        $archive = Join-Path $ArchiveRoot $fileName
        Save-LockedDownload $package.url $archive $package.sha256
        return $archive
    }
    $globalPackages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    $cached = Join-Path $globalPackages "$lowerId/$($package.version)/$fileName"
    if (Test-Path -LiteralPath $cached -PathType Leaf) {
        Assert-FileHash $cached $package.sha256
        return $cached
    }

    New-Item -ItemType Directory -Force -Path $inputRoot | Out-Null
    $archive = Join-Path $inputRoot $fileName
    Save-LockedDownload $package.url $archive $package.sha256
    return $archive
}

function Get-OfficialSource([string] $ArchiveRoot) {
    $path = Join-Path $ArchiveRoot 'source.zip'
    Save-LockedDownload $versions.upstreamSource.url $path $versions.upstreamSource.sha256
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $entry = $zip.GetEntry("CefSharp-$($versions.upstreamCommit)/CefSharp.snk")
        $stream = $entry.Open()
        try {
            if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $versions.upstreamStrongNameKeySha256) {
                throw 'Invalid upstream signing key.'
            }
        }
        finally { $stream.Dispose() }
    }
    finally { $zip.Dispose() }
    return $path
}

function Export-OfficialFiles([string] $Id, [hashtable] $Files) {
    $package = Get-LockedPackage $Id
    $zip = [IO.Compression.ZipFile]::OpenRead((Get-OfficialPackage $Id))
    try {
        foreach ($item in $Files.GetEnumerator()) {
            $entry = $zip.GetEntry($item.Key)
            if ($null -eq $entry) {
                throw "Missing $($item.Key) in $Id."
            }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $item.Value, $true)
            if ((Get-LockedAssets $package).Contains($item.Key)) {
                Assert-FileHash $item.Value (Get-LockedAssets $package)[$item.Key]
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Get-OfficialImplementations([string] $Component) {
    $package = Get-LockedPackage "CefSharp.$Component.NETCore"
    $prefix = if ($Component -eq 'Common') { 'runtimes/win-x64/lib/net6.0' } else { 'lib/net6.0-windows7.0' }
    $names = if ($Component -eq 'Common') { 'CefSharp.dll', 'CefSharp.Core.dll' } else { "CefSharp.$Component.dll" }
    foreach ($name in $names) {
        $path = "$prefix/$name"
        if ($Component -eq 'Common') {
            foreach ($target in $package.ridAssets.Keys) {
                if ($package.ridAssets[$target]["runtimes/$target/lib/net6.0/$name"] -ne $package.ridAssets['win-x64'][$path]) {
                    throw "Cannot share the official $name implementation across architectures ($target)."
                }
            }
        }
        if (!(Get-LockedAssets $package).Contains($path)) { throw "Missing official implementation $path" }
        [pscustomobject]@{ Package = $package.id; Path = $path; Name = $name; Hash = (Get-LockedAssets $package)[$path] }
    }
}

function Export-OfficialImplementations([string] $Directory, [string[]] $Components) {
    foreach ($component in $Components) {
        $files = @{}
        foreach ($asset in Get-OfficialImplementations $component) {
            $files[$asset.Path] = Join-Path $Directory $asset.Name
        }
        Export-OfficialFiles "CefSharp.$component.NETCore" $files
    }
}

function Initialize-RuntimeInputs {
    New-Item -ItemType Directory -Path $inputRoot -Force | Out-Null
    Export-OfficialFiles 'CefSharp.Common.NETCore' @{
        'ref/net6.0/CefSharp.dll' = Join-Path $inputRoot 'CefSharp.dll'
        'ref/net6.0/CefSharp.Core.dll' = Join-Path $inputRoot 'CefSharp.Core.dll'
        'ref/net6.0/CefSharp.Core.Runtime.dll' = Join-Path $inputRoot "official-$runtimeName"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead((Get-OfficialSource $inputRoot))
    try {
        $entry = $zip.GetEntry("CefSharp-$($versions.upstreamCommit)/CefSharp.snk")
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $inputRoot 'CefSharp.snk'), $true)
    }
    finally { $zip.Dispose() }
}

function Get-RuntimeBuildProperties([string] $BuildRoot, [Parameter(Mandatory)][string] $TargetRid) {
    $bindings = Join-Path $repoRoot "artifacts/$TargetRid/generated"
    return @('--artifacts-path', $BuildRoot, '-p:CefSignBackend=true', "-p:CefRid=$TargetRid",
        "-p:CefBindings=$bindings", "-p:CefSharpRuntimeInputs=$inputRoot")
}

function Initialize-WindowsBindings([string] $TargetRid) {
    & python "$PSScriptRoot/../../tools/AbiProbe/verify.py" $TargetRid --generate-only
    if ($LASTEXITCODE -ne 0) { throw "Windows CEF binding generation failed (exit $LASTEXITCODE)." }
}

function Assert-RuntimeIdentity([string] $Path) {
    $official = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $inputRoot "official-$runtimeName"))
    $actual = [Reflection.AssemblyName]::GetAssemblyName($Path)
    if ($actual.FullName -cne $official.FullName -or
        [Convert]::ToHexString($actual.GetPublicKey()) -cne [Convert]::ToHexString($official.GetPublicKey())) {
        throw "Runtime identity mismatch. Expected $($official.FullName), got $($actual.FullName) at $Path."
    }
    # Strong names hash the PE headers and raw sections, excluding the signature itself.
    $bytes = [IO.File]::ReadAllBytes($Path)
    $reader = [Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($bytes))
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA1)
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $headers = $reader.PEHeaders
        $pe = $headers.PEHeaderStartOffset
        $signature = $headers.CorHeader.StrongNameSignatureDirectory
        $offset = 0
        if (!($headers.CorHeader.Flags -band [Reflection.PortableExecutable.CorFlags]::StrongNameSigned) -or
            !$headers.TryGetDirectoryOffset($signature, [ref]$offset)) { throw "Unsigned assembly $Path." }
        [Array]::Clear($bytes, $pe + 64, 4)
        $directories = if ($headers.PEHeader.Magic -eq 'PE32Plus') { 112 } else { 96 }
        [Array]::Clear($bytes, $pe + $directories + 32, 8)
        $hash.AppendData($bytes, 0, ($pe + $headers.CoffHeader.SizeOfOptionalHeader + 40 * $headers.SectionHeaders.Length))
        foreach ($section in $headers.SectionHeaders) {
            $start = $section.PointerToRawData
            $end = $start + $section.SizeOfRawData
            if ($offset -ge $start -and $offset -lt $end) {
                $hash.AppendData($bytes, $start, ($offset - $start))
                $start = $offset + $signature.Size
            }
            $hash.AppendData($bytes, $start, ($end - $start))
        }
        $key = $official.GetPublicKey()
        $parameters = [Security.Cryptography.RSAParameters]::new()
        $parameters.Modulus = [byte[]]$key[($key.Length - 1)..32]
        $parameters.Exponent = [byte[]]$key[31..28]
        $rsa.ImportParameters($parameters)
        $signed = [byte[]]$bytes[($offset + $signature.Size - 1)..$offset]
        if (!$rsa.VerifyHash($hash.GetHashAndReset(), $signed, [Security.Cryptography.HashAlgorithmName]::SHA1,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw "Invalid strong name for $Path." }
    }
    finally { $rsa.Dispose(); $hash.Dispose(); $reader.Dispose() }
    Write-Host $actual.FullName
}
