# Build and test

See [build and test details](build-and-test-details.md) for implementation notes, diagnostics and reports.

## Prerequisites

Use PowerShell 7 at the repository root with a .NET 8 compatible SDK, .NET 8 runtime, Python 3.12, Clang and the platform SDK. Set `$rid` to match the host.

Local builds use the default SDK. To match [CI](../.github/global.json), install SDK 8.0.428 with runtime 8.0.34 and run `Copy-Item .github/global.json ./global.json` in a clean checkout. Remove the root copy afterwards.

| RID | Additional requirements |
| --- | --- |
| [`win-x64`](windows-offscreen.md) | Windows SDK, Visual C++ x64 build tools, an x64 .NET SDK and Microsoft.WindowsDesktop.App 8.0.34. Windows bootstrap builds need the win-x64 host pack 8.0.34. Sign in to a desktop session for GUI, control and package switching tests. |
| [`linux-x64`](linux-offscreen.md) | Install binutils and the shared libraries required by CEF as listed in the [Linux CI job](../.github/workflows/ci.yml) and use Xvfb and xauth for browser tests. Sandboxed runs require a non-root session with [user namespaces and seccomp](linux-offscreen.md#console-browser). |
| [`osx-arm64`](macos-offscreen.md) | Install the Xcode command-line tools. See [desktop checks](../tests/Gui/README.md) for mouse permissions and interactive runs. |

```powershell
dotnet --version
dotnet --list-runtimes
$rid = 'win-x64' # Match the host.
$python = if ($IsWindows) { 'python' } else { 'python3' }
```

## Build

Use `Debug` or `Release` for [Runtime outputs](build-and-test-details.md#build-inputs-and-outputs) under `artifacts/runtime/<rid>/<configuration>/`. The [console host probe](build-and-test-details.md#verification-reports) requires Release.

```powershell
pwsh ./eng/pinvoke/build.ps1 -Rid $rid -Configuration Release
& $python -B eng/pinvoke/verify_offscreen_host.py
```

### Visual Studio

On Windows x64, run `.\open-vs.bat` or `pwsh ./open-vs.ps1` for Visual Studio 2022 17.14 or later. Build individual projects from the CLI. Pass `-RefreshDemoPackages` to the PowerShell launcher after changing the Runtime or deployment targets.

### Run the browser demos

```powershell
pwsh ./eng/pinvoke/prepare-demo-packages.ps1 -Refresh
dotnet build demos/WinForms -p:Platform=x64
dotnet build demos/Wpf -p:Platform=x64
```

Select WinFormsDemo or WpfDemo and press F5 in Debug. See [demo checks](../tests/Gui/README.md#demo-applications).

## Pack

### Product version

Set the version in [versions.lock.json](../eng/pinvoke/versions.lock.json). Keep `officialVersion` identical to upstream CefSharp. Reset `pinvokeRevision` to 0 when changing upstream versions. Increment it for each independent PInvoke release on the same upstream version. Set `pinvokePrerelease` to `preview.N` or `rc.N` with N starting at 1, then clear it to `""` for a stable release. Tag releases with `v` followed by the package version.

| Official | Revision | Prerelease | Package | Assembly | File |
| --- | --- | --- | --- | --- | --- |
| 158.0.70 | 0 | preview.1 | 158.0.70-preview.1 | 158.0.70.0 | 158.0.70.0 |
| 158.0.70 | 0 | | 158.0.70 | 158.0.70.0 | 158.0.70.0 |
| 158.0.70 | 2 | rc.1 | 158.0.70.2-rc.1 | 158.0.70.0 | 158.0.70.2 |
| 158.0.70 | 2 | | 158.0.70.2 | 158.0.70.0 | 158.0.70.2 |

[Shared build properties](../eng/pinvoke/Version.props) apply to the backend, Runtime, Hosting, OffScreen and packaging projects. The SDK appends the Git commit to the informational version in a Git checkout. Upstream binaries retain their original metadata. The independent Core package uses the same product version. Windows desktop previews and CI candidates replace the prerelease label with a unique validation suffix. Keep all eight compatibility packages at one version.

### Local packages

```powershell
# Independent core on any supported host
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -Configuration Release -Core

# Windows desktop preview only
if ($IsWindows) { pwsh ./eng/pinvoke/pack.ps1 -Rid win-x64 -OutputRoot artifacts/desktop-preview }
```

The six-package Windows preview cannot verify the cross-platform control.

### Cross-platform candidate

Build Release at the same commit on all three hosts. Use one unique version across hosts (replace the example suffix) and an unused output root per host.

```powershell
. ./eng/pinvoke/runtime-inputs.ps1
$base = (Get-PInvokeVersion).Split('-')[0]
$version = "$base-candidate.123.1"
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -CandidateVersion $version -OutputRoot artifacts/staging
```

To stage the locked product version instead, set `$version = Get-PInvokeVersion` and replace `-CandidateVersion $version` with `-Product` on every host. Use fresh staging and feed directories. The same assembly command below builds the local feed. CI evidence still requires a unique candidate version.

Collect the three `artifacts/staging/<rid>` directories under `artifacts/inputs` on one host at that commit. Assemble the [eight-package feed](build-and-test-details.md#candidate-feed) in a fresh directory and build the shared business DLL once.

```powershell
& $python -B eng/pinvoke/candidate.py assemble artifacts/inputs artifacts/candidate $version Release
. ./eng/pinvoke/runtime-inputs.ps1
Initialize-RuntimeInputs
Invoke-Dotnet build tests/Integration/SharedOffScreen -c Release -o artifacts/shared
```

### Package verification

Copy `artifacts/candidate` (including `package-contract.json`) and `artifacts/shared/SharedOffScreen.dll` to each host. Alternatively extract `candidate-feed` and `business` from the same CI run into `artifacts/candidate` and `artifacts/shared` respectively.

```powershell
$env:CefSharedOffScreen = (Resolve-Path artifacts/shared/SharedOffScreen.dll).Path
$source = @{ PackageFeed = 'artifacts/candidate/feed'; PackageManifest = 'artifacts/candidate/package-contract.json' }
& ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Packaging @source
if ($IsWindows) {
    & ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Switch @source
    & ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite WindowsControls @source
    & ./eng/pinvoke/prepare-demo-packages.ps1 @source
}
```

## Test

Replace `Abi` with the relevant suite. For `Packaging` and `Switch`, use the [package verification commands](#package-verification).

```powershell
pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Abi
```

### Verification suites

| Suite | Hosts | What it checks |
| --- | --- | --- |
| `Abi` | All | [Generated bindings, native layouts, calling conventions and core package](cef-abi.md) |
| `Integration` | All | Browser lifecycle, renderer and OffScreen behavior on [Windows](windows-offscreen.md#verification), [Linux](linux-offscreen.md#verification) and [macOS](macos-offscreen.md#verification) |
| `Gui` | All | [Windows controls, Linux Xvfb rendering and macOS AppKit behavior](../tests/Gui/README.md) |
| `Stability` | All | 20 cold starts and 100 create/close cycles, optionally with [stress and performance measurements](#performance) |
| `Contracts` | All | [Runtime binding and reference resolution](runtime-binding.md#facade-binding) |
| `Packaging` | All | [NuGet assets, published consumers and loaded modules](build-and-test-details.md#deployment-checks) |
| `WindowsControls` | Windows | [Official and replacement WPF, WinForms and shared OffScreen behavior](runtime-binding.md#acceptance) |
| `Switch` | Windows | [WPF, WinForms and OffScreen package round trips](../tests/Switch/README.md) |

On Windows, `Gui` and `WindowsControls` run the same automated checks. Choose `Gui` for interactive review.

### API behavior evidence

Run `Contracts` on each RID and `WindowsControls` on Windows with the CI SDK. Allow time for 54 isolated browser creations per control for the settings comparisons and two more for control and input probes. Linux permission checks require `xvfb-run` and `xauth` alongside the display-free run. To exercise native print cancellation locally, set `CEF_PINVOKE_TEST_PRINT_DIALOG=1` on a disposable Windows desktop before starting the suites. The macOS source host uses `CEF_PINVOKE_TEST_PRINT_PANEL=1` to watch for a new AppKit print panel and cancel it. Full WPF command coverage requires a GitHub-hosted Windows desktop for the clipboard, source viewer and print checks. See [API behavior evidence](build-and-test-details.md#api-behavior-evidence) for probe details and report interpretation.

To replay coverage locally, check out the tested commit. From the same CI run, extract the three `runtime-contracts-*` artifacts into separate folders under `artifacts/reports/contracts` and `source-comparison` into `artifacts/reports`.

```powershell
python -B tests/Contracts/behavior_coverage.py artifacts/reports (git rev-parse HEAD)
```

Run the negative tests without starting CEF.

```powershell
python -B tests/Contracts/test_behavior_coverage.py
python -B tests/Integration/SharedOffScreen/test_comparison.py
```

### Verification options

| Option | Suite | When to use it |
| --- | --- | --- |
| `-PackagingSmoke` | `Packaging` | Run the default deployment and provider checks used by pull requests. |
| `-Performance` | `Stability` | Add [ten-minute stress and performance checks](#performance). |
| `-Stability` | `Integration` | Include the stability checks in a local integration run. |
| `-ExcludeGui` | `Integration` | Match [CI](../.github/workflows/ci.yml), which runs `Gui` separately. Use without `-Stability` or `-AutomatedDrag`. |
| `-Interactive` | `Gui` | Perform [manual checks](../tests/Gui/README.md#interactive-review) on Windows or macOS. |
| `-AutomatedDrag` | `Gui`, `Integration` | [Drag a real macOS title bar](../tests/Gui/README.md#automated-macos-drag) without `-Interactive`. |
| `-Control` | `Switch` | Limit the run to `Wpf`, `WinForms` or `OffScreen`. |

### Performance

Use an idle host. Windows needs a signed-in desktop, about 12 GiB per run and [`@source`](#package-verification) for the WPF comparison. See [measurements and repeatability](build-and-test-details.md#performance-measurements).

```powershell
if ($IsWindows) {
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Stability -Performance @source
} else {
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Stability -Performance
}
```

## Candidate verification

Run [CI](../.github/workflows/ci.yml) with `candidate` enabled and `runtimeOnly` and `officialOnly` disabled. The shared business build fixes the candidate version for all three RIDs. Rerunning failed jobs retains that version. A full rerun creates a new version. Check out the tested commit. Extract each artifact under its own name in `artifacts/evidence`. Copy the JSON files from `shared-comparison` to the evidence root. Preserve [paths and file bytes](build-and-test-details.md#ci-workflows-and-candidate-evidence).

```powershell
& $python -B eng/pinvoke/verify_upgrade.py artifacts/evidence --output artifacts/verification.json
& $python -B tests/Switch/test_upgrade.py
& $python -B eng/pinvoke/compare_versions.py HEAD artifacts/diff.json
```

Optionally add `--business artifacts/business/business.json` to `verify_upgrade.py` for the [business application](../tests/Switch/README.md#business-application). Review local differences before updating baselines.

## Official inputs and contracts

On Windows x64 use an empty archive directory for a fresh download. Add `-DistributionRoot artifacts/cef-cache` to `verify-inputs.ps1` to check all three downloaded CEF archives.

```powershell
pwsh ./eng/pinvoke/verify-inputs.ps1 -ArchiveRoot artifacts/official-inputs
pwsh ./eng/pinvoke/export-official.ps1
pwsh ./eng/pinvoke/verify-official-contracts.ps1
pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke -NuGetSource "$PWD/artifacts/official-inputs"
pwsh ./eng/pinvoke/run-official.ps1 -Mode Measure -NuGetSource "$PWD/artifacts/official-inputs"
```

Use the CI SDK and runtime for [Common inspection](runtime-binding.md#facade-binding) on each matching host. For [official baselines and report comparison](build-and-test-details.md#official-baselines-and-contracts), use CI with only `officialOnly` enabled.

```powershell
pwsh ./eng/pinvoke/export-official.ps1 -CommonOnly
dotnet run --project tools/ContractExtractor -c Release -- --common $rid artifacts/common-assets (git rev-parse HEAD) "artifacts/common-$rid.json"
```
