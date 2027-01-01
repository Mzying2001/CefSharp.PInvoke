function Assert-CefTarget([string] $Rid) {
    $targets = (Get-Content "$PSScriptRoot/versions.lock.json" -Raw | ConvertFrom-Json -AsHashtable).cef.distributions
    if (!$targets.Contains($Rid)) { throw "Unknown CEF target: $Rid" }
    $current = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    if ($current -ne $Rid -and !($current -eq 'win-x64' -and $Rid -eq 'win-x86')) {
        throw "Cannot run $Rid on $current."
    }
}
