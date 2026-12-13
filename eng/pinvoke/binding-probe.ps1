function Get-RuntimeReferenceSets([switch] $CommonOnly) {
    $path = Join-Path $repoRoot "contracts/$($versions.contractProfile)/assembly-refs.json"
    $contract = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    foreach ($source in $contract.assemblies | Where-Object { $_.asset.role -eq 'implementation' }) {
        if ($CommonOnly -and $source.asset.assemblyFullName -notmatch '^CefSharp(?:\.Core)?,') { continue }
        $references = [ordered]@{}
        $parents = @{}
        foreach ($type in $source.typeRefs) {
            $parents[$type.token] = $type.name
            if ($type.name.StartsWith('[CefSharp.Core.Runtime]')) {
                $references[$type.token] = $type.name
            }
        }

        foreach ($type in $source.typeSpecs) {
            $parents[$type.token] = $type.signature.display
            if ($type.signature.display.Contains('[CefSharp.Core.Runtime]')) {
                $references[$type.token] = $type.signature.display
            }
        }

        foreach ($member in $source.memberRefs) {
            if ($references.Contains($member.parent) -or $member.signature.display.Contains('[CefSharp.Core.Runtime]')) {
                $owner = $parents[$member.parent] ?? $member.parent
                $references[$member.token] = "${owner}::$($member.name) $($member.signature.display)"
            }
        }

        foreach ($method in $source.methodSpecs) {
            if ($references.Contains($method.method) -or $method.signature.display.Contains('[CefSharp.Core.Runtime]')) {
                $owner = $references[$method.method] ?? $method.method
                $references[$method.token] = "$owner <$($method.signature.display)>"
            }
        }

        @{
            assembly = $source.asset.assemblyFullName
            references = @($references.GetEnumerator() | ForEach-Object { @{ token = $_.Key; signature = $_.Value } })
        }
    }
}

function Invoke-BindingProbe([string] $Directory, [string] $Executable, [string] $Mode) {
    $stdout = Join-Path $Directory "$Mode.json"
    $stderr = Join-Path $Directory "$Mode.stderr.txt"
    $options = if ($IsWindows) { @{ WindowStyle = "Hidden" } } else { @{} }
    $process = Start-Process -FilePath (Join-Path $Directory $Executable) -ArgumentList $Mode `
        -WorkingDirectory $Directory -RedirectStandardOutput $stdout -RedirectStandardError $stderr `
        @options -PassThru
    try {
        if (-not $process.WaitForExit(30000)) {
            if ($IsWindows) { Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -eq $process.Id -or $_.ParentProcessId -eq $process.Id } |
                Select-Object ProcessId, ParentProcessId, ExecutablePath | ConvertTo-Json -AsArray | Set-Content "$Directory/$Mode-tree.json" }
            $process.Kill($true)
            $process.WaitForExit()
            throw "Binding probe timed out (PID $($process.Id)). See $stdout and $stderr."
        }
        if ((Get-Item -LiteralPath $stdout).Length -eq 0) {
            throw "Binding probe exited with code $($process.ExitCode) without a report. See $stderr."
        }
        $report = Get-Content -LiteralPath $stdout -Raw | ConvertFrom-Json -AsHashtable
        $report.exitCode = $process.ExitCode
        return $report
    }
    finally {
        $process.Dispose()
    }
}

function Assert-ProbeAssembly($Report, [string] $ExpectedPath, [string] $ExpectedHash) {
    $expectedIdentity = [Reflection.AssemblyName]::GetAssemblyName($ExpectedPath).FullName
    $actual = @($Report.assemblies | Where-Object identity -ceq $expectedIdentity)
    if ($actual.Count -ne 1 -or $actual[0].path -ne $ExpectedPath -or $actual[0].sha256 -ne $ExpectedHash) {
        throw "Expected one loaded assembly $expectedIdentity at $ExpectedPath with SHA256 $ExpectedHash."
    }
}
