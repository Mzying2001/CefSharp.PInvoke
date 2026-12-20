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
$base = (Get-Content eng/pinvoke/versions.lock.json -Raw | ConvertFrom-Json).officialVersion
$version = "$base-candidate.123.1"
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -CandidateVersion $version -OutputRoot artifacts/staging
```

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

Run `Contracts` on each RID to produce `member-inventory.json`, `member-links.json` and `runtime-findings.json` beside `runtime-binding.json`. Each record identifies the reference asset and token. The inventory links decoded method signatures to implementations, call sites and candidate scenarios. Check direct exceptions and declaration differences against `runtime-method-gaps.json` and unresolved references against `runtime-gaps.json`. Review static candidates before classifying them as defects.

On Windows, `Contracts` also writes `public-data/` in the run directory. Join `paths.json` to the inventory by asset and token. Its static paths follow managed calls, async state machines and interface links. Reflection and dynamic dispatch can hide additional paths. Inspect `roundtrip.json` for enum values, serialized inputs and load failures. The design-time WinForms designer needs Microsoft.DotNet.DesignTools.Server, which the runtime deployment omits.

The [DevTools recording client](../tests/Contracts/PublicData/ProtocolProbe.cs) checks 634 methods with explicit arguments and optional defaults, successful and faulted tasks, and 224 event subscriptions and removals. See `protocol.json` for commands and parameter keys. These tests exercise the generated client independently of Chromium. Only browser observations count in the protocol coverage report.

The Windows controls fixture compares `managed.json` in the two results directories. It exercises 17 event argument types and 74 methods on 19 handler classes with proxy inputs, including valid and invalid frames. These observations cover managed defaults. Native callback delivery needs separate browser assertions.

Run `WindowsControls` with the CI SDK to compare child frame events, navigation history, focus and content retrieval with the official desktop implementation. Inspect `official-results/process.json` and `results/process.json` in the reported controls directory for the OffScreen settings, network and page probes. The shared fixture exercises task schedulers, delayed execution, global utilities, cross-origin fetches and a custom scheme page. Separate Windows processes test the external pump against the official Runtime and the native loop on the replacement. The official 158.0.70 Runtime hit a native breakpoint during shutdown after its blocking loop returned. The network fixture deliberately terminates one isolated renderer and checks the notification. The `cookie-restart-*` directories record separate write and read processes. The console host repeats the cookie restart check under `cookie-restart`.

The Windows fixture checks popup cancellation and handoff, native DevTools, find results, a one-page `search.pdf`, menu commands, file and script dialogs, drag events, shortcut handling, touch coordinates and audio packets. It uses a fake media source and rejects capture. Compare `wpfContracts` and `gui.checks.formsContracts` in the two `browser.json` files. The shared `drag.payload` and `drag.reset` checks cover cloning, file isolation and resetting empty file contents. Check the replacement `runtime.log` for zero callback roots after shutdown.

The shared controls check uncaught exceptions before enabling the DevTools Runtime domain because disabling it can clear V8 stack capture. Run the content size query after the first DevTools observer attaches. Check `renderer.context`, `binding.repository`, `binding.callback`, `binding.message`, `host.protocol` and `devtools.events` in the host assertions. The OffScreen `devtools.domains` check correlates frame and request IDs, DOM mutation, target discovery and typed console events. The Integration `script-lifecycle.json` report includes DevTools cancellation on close and evaluation after renderer replacement.

For non-interface entry points, follow [message loop initialization](../tests/Gui/WindowsControls/MessageLoops.cs), [control creation, script extensions and DisplayHandler dispatch](../tests/Gui/WindowsControls/Interactions.cs), [DevTools client creation and event arguments](../tests/Integration/SharedOffScreen/DevToolsProbe.cs) and [settings, time conversions and request wrappers](../tests/Integration/SharedOffScreen/ObjectContracts.cs). Compare `request.mutable` and `request.wrappers` in both desktop processes. The [frame POST](../tests/Integration/SharedOffScreen/Navigation.cs) checks the new payload after assignment while the getter still returns the original object.

All control hosts check the loaded address, browser ID lookup and shared JavaScript repository in `control.identity`. The shared `control.lifetime` check keeps a browser open while closing two others from a loading callback via the CEF UI queue. The `render.external` check requests an animation frame and waits for the expected pixel after sending external frames. On Windows, compare `sharedTexture` in both `browser.json` files. Check `probes.texture` in the Windows console host’s `process.json` for the .NET 8 result. A `cpu` result verifies software fallback only. The ABI probe separately checks the borrowed texture handle, popup rectangle and callback cleanup.

The CI `compare-controls` job checks the official Windows baseline and five host runs, then publishes `behavior-coverage` as JSON and Markdown. In `behavior-coverage.json`, each interface has a host map. A host needs all applicable members or the corresponding lifecycle assertion for a marker interface. Before aggregation, each RID inventory must match the locked reference metadata for all 19,160 declarations, including tokens, signatures, constants and accessor relationships. The package lock supplies the expected hashes for the six reference assets. The `behavior-coverage.declarations.json` inventory lists the six reference hashes, declaration groups, signatures, constants, accessor links and direct callers or implementations. Its pending entries include declarations outside the interface comparison. The `behavior-coverage.outstanding.json` report lists missing, partial and pending interface members by host, including overload signatures, plus Runtime findings by RID. The `behavior-coverage.devtools.json` report groups the locked reference and implementation declarations by domain and marks individually observed commands and events. The contract tests also compare public constants, enum storage and ordered instance fields on types with layout metadata across the five locked managed reference and implementation pairs.

For candidate verification, match the commit in `source-comparison`, `package-comparison` and `shared-comparison/host-verification.json`. Check the business DLL hash across both sets of runs. Compare the package digests, frozen plugin and restored phase in each Windows `switch-report.json` with `candidate-verification.json`. Check `desktopReview` separately from the automated result.

For a local replay, extract the three `runtime-contracts-*` artifacts into separate folders under `artifacts/reports/contracts` and extract `source-comparison` into `artifacts/reports` at the same checkout. Run `python -B tests/Contracts/behavior_coverage.py artifacts/reports (git rev-parse HEAD)` in PowerShell. Run `python -B tests/Contracts/test_behavior_coverage.py` and `python -B tests/Integration/SharedOffScreen/test_comparison.py` for negative cases without starting CEF.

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

Run [CI](../.github/workflows/ci.yml) with `candidate` enabled and `runtimeOnly` and `officialOnly` disabled. Check out the tested commit. Extract each artifact under its own name in `artifacts/evidence`. Copy the JSON files from `shared-comparison` to the evidence root. Preserve [paths and file bytes](build-and-test-details.md#ci-workflows-and-candidate-evidence).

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
