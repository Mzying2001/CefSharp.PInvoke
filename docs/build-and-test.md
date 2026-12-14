# Build and test

## Prerequisites

Run the commands from the repository root in PowerShell 7. Install the SDK pinned by [global.json](../global.json) (8.0.428 with runtime 8.0.34), Python 3.12, Clang and the platform SDK for backend development. Set `$rid` to the runtime identifier (RID) matching your host.

| RID | Additional requirements |
| --- | --- |
| [`win-x64`](windows-offscreen.md) | Windows SDK, Visual C++ x64 build tools, x64 .NET 8 SDK and .NET 8 Desktop runtime. Sign in to a desktop session for GUI, control and package switching tests. |
| [`linux-x64`](linux-offscreen.md) | Install binutils and the shared libraries required by CEF as listed in the [Linux CI job](../.github/workflows/ci.yml) and use Xvfb and xauth for browser tests. Sandboxed runs require [user namespaces and seccomp](linux-offscreen.md#portable-browser). |
| [`osx-arm64`](macos-offscreen.md) | Install the Xcode command-line tools. See [desktop checks](../tests/Gui/README.md) for mouse permissions and interactive runs. |

```powershell
$rid = 'win-x64' # Use 'linux-x64' or 'osx-arm64' on the corresponding host.
```

## Build

The build prepares the signed `net8.0` OffScreen control under `artifacts/runtime/<rid>/<configuration>/offscreen`. It checks the locked CefSharp archive and signing key, applies the edits in [the source manifest](../src/CefSharp.OffScreen/sources.json) in the intermediate directory and checks each resulting file hash before compilation. The output includes the upstream license and modification notice. After a Release build, run `python -B eng/pinvoke/verify_offscreen_host.py` (use `python3` on Unix) to verify the console host. It checks the loaded Common, Runtime, Hosting and control hashes, exception propagation, the renderer handshake, 1× and 2× rendering, PNG pixels and shutdown. Reports are under `artifacts/runtime/<rid>/offscreen-host/`. [Three-platform verification](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49195199974) covers the source-built control with both original Common assemblies. The Linux source probe uses a managed helper with the sandbox disabled. Package sandbox verification runs separately.

Check `dotnet --version` and `dotnet --list-runtimes` before building. Windows desktop runs require Microsoft.WindowsDesktop.App 8.0.34. For an isolated SDK, prepend its installation directory to `PATH` and set `DOTNET_ROOT` for the CLI session. Keep project-specific runtime overrides out of Visual Studio so ServiceHub can use its private runtime. Build individual project files from the command line and open the solution in Visual Studio.

```powershell
pwsh ./eng/pinvoke/build.ps1 -Rid $rid -Configuration Release
```

Windows and Linux builds publish the subprocess apphost. macOS assembles the host and helper app bundles. All three builds produce a net8.0 Runtime under `artifacts/runtime/<rid>/<configuration>/runtime/` and [verify its strong name](runtime-binding.md#runtime-build).

Projects under `src/` generate XML documentation and treat missing comments on externally visible APIs as compiler error `CS1591`. Write the comments in English and document platform limits and lifetime requirements where they affect callers.

### Visual Studio

On Windows x64, run `open-vs.bat` or `pwsh ./open-vs.ps1` to prepare the bindings and the three control reference assemblies and open the solution in Visual Studio 2022 17.14 or later. Build individual projects for the selected RID. The launcher prepares or reuses the verified local demo packages. Use `-RefreshDemoPackages` after changing the Runtime or deployment targets.

### Run the browser demos

Run `pwsh ./eng/pinvoke/prepare-demo-packages.ps1 -Refresh` once, then `dotnet build demos/WinForms -p:Platform=x64` and `dotnet build demos/Wpf -p:Platform=x64`. In Visual Studio select WinFormsDemo or WpfDemo as the startup project and press F5 in Debug. Select the second local page and try Back and Forward. Each demo has its own profile. Launching it again activates the first window.

## Pack

For a cross-platform candidate, run a Release build first on each matching host at the same commit. Pass one unique version to all three runs of `pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -CandidateVersion $version -OutputRoot <new-directory>`, for example `158.0.70-candidate.<run-id>.<attempt>`. The RID subdirectory contains the native package, managed inputs and a SHA256 manifest. Keep these inputs separate from local development feeds. Collect all three subdirectories below one input root. Run `python -B eng/pinvoke/candidate.py assemble <inputs> <output> <version> Release` at the matching commit to verify the manifests and Runtime surfaces and create the eight-package feed.

```powershell
# Independent core on any supported host
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -Configuration Release -Core

# Compatibility packages for the current host
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -Configuration Release
```

The script prints the local feed path. Use a fresh `-OutputRoot` to choose its parent. On Windows the script creates six packages with a unique prerelease version. Use the same [Windows deployment](runtime-binding.md#windows-packages) for each check.

```powershell
$root = Join-Path $PWD "artifacts/desktop/$([guid]::NewGuid())"
pwsh ./eng/pinvoke/pack.ps1 -Rid win-x64 -OutputRoot $root
if ($LASTEXITCODE) { throw 'Windows pack failed' }
$source = @{ PackageFeed = "$root/feed"; PackageManifest = "$root/package-contract.json" }
foreach ($suite in 'Packaging', 'Switch', 'WindowsControls') {
    & ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite $suite @source
}
& ./eng/pinvoke/prepare-demo-packages.ps1 @source
```

A `net8.0` class library references `CefSharp.PInvoke.OffScreen`. A console application specifies its RID before restore and references both `CefSharp.PInvoke.OffScreen` and `CefSharp.PInvoke.Native.<rid>` at the same exact version. Linux deploys files beside the executable. macOS deploys an application bundle. See [the console host](runtime-binding.md#windowless-console-host).

CI distributes a single `candidate-feed` artifact and a separate `business` artifact. To repeat those checks, set `CefSharedOffScreen` to the absolute path of the downloaded `SharedOffScreen.dll` and pass `-PackageFeed <candidate>/feed -PackageManifest <candidate>/package-contract.json` to the verification script. Each runner verifies the package hashes before restore.

The browser checks the default renderer helper and the locked ICU data before CEF initialization. A missing helper or corrupt `icudtl.dat` reports the RID and path. Restore the matching package payload if the reported SHA256 differs.

Linux Release packages use `objcopy --strip-debug` on a copy of the verified `libcef.so` to stay within the [NuGet.org upload limit](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package#package-size-limits). Debug packages retain the original file. Packaging compares the ELF dynamic symbols and notes, including the build ID, and records both file hashes in the publish manifest.

Both packers inspect the finished NuGet archives before reporting success. The contract check validates the dependency versions, managed asset paths, original assembly hashes, public signatures and renderer protocol. Compare `package-contract.json` with the versioned contract when reviewing changes. The baseline covers the replacement API subset. New members can extend it after verification.

NuGet packages include XML documentation alongside the public assemblies built by this repository. The Portable package also includes the facade documentation beside the compile-time assembly, where IDEs can use it for IntelliSense.

Full CI records runner metadata and available diagnostic paths in each `environment-*` artifact. The scheduled run and the manual candidate option check all three package matrices against the host reports and archive `release-verification.json` in `shared-comparison`. The report records the tested macOS configuration under `macOSPreview` and unverified distribution scenarios under `deferred`. This check does not publish packages.

CI runs Packaging on a fresh runner for each RID, separately from the source-based integration jobs. Both matrices must pass before the cross-host comparison. The Packaging suite builds a new feed under `artifacts/runtime/<rid>/packaging/<run>/`, restores each entry with an isolated cache, publishes and runs the consumer. Its `publish-manifest.json` records origins, hashes, loaded modules and platform file attributes or modes. Windows writes a manifest for each control in Debug and Release. CI distributes the same Windows feed and SHA256 manifest to Switch, packaged controls and WPF measurements. The portable packages retain their separate version. Each SDK consumer runs from a separate working directory, navigates a page, evaluates JavaScript and verifies the renderer handshake PID against the published helper. The suite checks helper exit after shutdown.

The portable suite tests framework-dependent and self-contained consumers with `PublishSingleFile` both off and on. The single-file setting bundles managed code. Keep the published helper, native libraries, resources and macOS bundle layout intact. See `deployment-report.json` for mode-specific manifests and process reports. The portable consumers also run the shared browser scenario and record renderer and shutdown evidence.

The full suite also runs isolated copies of the OffScreen deployment with a missing native library, missing helper, corrupt ICU data, wrong CEF API hash or incompatible renderer handshake. macOS checks a broken bundle signature separately. See `failure-report.json` and `failures/<case>/diagnostic.log`. A crash, timeout or surviving helper fails the test. On Windows the consumer waits for the main frame V8 context before evaluating JavaScript. The failure runner checks for surviving child processes before removing the copy. macOS process reports record the application path alongside the system process lookup.

`conflict-report.json` covers direct and transitive conflicts, a corrected dependency, and a wrong RID. Windows also checks direct and transitive official Common dependencies, missing or conflicting Native packages, version mismatches, shared controls and a library without a RID. See [dependency compatibility](support.md#dependency-compatibility).

## Test

Replace `Abi` in the example below with the suite that covers your changes. Use `Abi` for interop bindings.

```powershell
pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Abi
```

To reproduce the Runtime checks in [CI](../.github/workflows/ci.yml), dispatch the workflow with `runtimeOnly` enabled and `officialOnly` disabled. It runs Debug and Release builds, Abi, Contracts and Integration on each RID, WindowsControls on Windows and the independent portable browser on macOS. Use `officialOnly` separately for the official baselines.

### Verification suites

| Suite | Hosts | What it checks |
| --- | --- | --- |
| `Abi` | All | [Generated bindings, native layouts, calling conventions and core package](cef-abi.md) |
| `Integration` | All | Browser lifecycle, renderer and OffScreen behavior on [Windows](windows-offscreen.md#verification), [Linux](linux-offscreen.md#verification) and [macOS](macos-offscreen.md#verification) |
| `Gui` | All | [Windows controls, Linux Xvfb rendering and macOS AppKit behavior](../tests/Gui/README.md) |
| `Stability` | All | 20 cold starts and 100 create/close cycles, optionally with [stress and performance measurements](#performance) |
| `Contracts` | All | [Runtime binding and reference resolution](runtime-binding.md#facade-binding) |
| `Packaging` | All | [NuGet assets, published consumers and loaded modules](#pack) |
| `WindowsControls` | Windows | [Official and replacement WPF, WinForms and shared OffScreen behavior](runtime-binding.md#acceptance) |
| `Switch` | Windows | [WPF, WinForms and OffScreen package round trips](../tests/Switch/README.md) |

On Windows, `Gui` and `WindowsControls` run the same automated checks. Choose `Gui` for interactive review.

### Verification options

| Option | Suite | When to use it |
| --- | --- | --- |
| `-PackagingSmoke` | `Packaging` | Run the default deployment and provider checks used by pull requests. |
| `-Performance` | `Stability` | Add the ten-minute stress run and the Windows official WPF comparison. |
| `-Stability` | `Integration` | Include the stability checks in a local integration run. |
| `-ExcludeGui` | `Integration` | Match [CI](../.github/workflows/ci.yml), which runs `Gui` separately. Use without `-Stability` or `-AutomatedDrag`. |
| `-Interactive` | `Gui` | Perform [manual checks](../tests/Gui/README.md#interactive-review) on Windows or macOS. |
| `-AutomatedDrag` | `Gui`, `Integration` | [Drag a real macOS title bar](../tests/Gui/README.md#automated-macos-drag) without `-Interactive`. |
| `-Control` | `Switch` | Limit the run to `Wpf`, `WinForms` or `OffScreen`. |

### Performance

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Stability -Performance` on an otherwise idle host. Windows also needs a signed-in desktop and about 12 GiB per run for the isolated WPF deployments and caches. Use a short checkout path if MSBuild reports MSB3030 for a restored RuntimeInformation DLL near the Windows path limit. Linux can use `python3 -B eng/pinvoke/verify_linux_integration.py --stability-only --performance`. For the extra sandbox checks in the standalone Stability suite, omit `-Performance`.

Inspect `artifacts/<rid>/integration/<run>/performance.json` and the [lifecycle journals](offscreen-verification.md#lifecycle-measurements). Each host reports cold and warm first paint, CPU, allocation and working set trends. Compare warm RSS with managed heap samples after forced collections, callback roots, CEF logs and native diagnostics before attributing a rise to a leak. The [Windows comparison](../tests/Switch/README.md#official-baselines) applies the frozen limits to matching WPF runs only. All hosts require complete journals, successful shutdown and clean helper exit.

For the separate WPF repeatability check, use a fresh output directory on the recorded Windows desktop at 100% scaling. Run `pwsh ./eng/pinvoke/measure-wpf.ps1 -Repeatability -OutputRoot artifacts/diagnostics/wpf-series`. All three consecutive pairs must pass the frozen limits on that machine. See [replaying the measurements](../tests/Switch/README.md#official-baselines).

## Upstream upgrade and rollback

Keep the previous verified commit available. Lock the exact NuGet versions, upstream commit, official assets, CEF archives, version headers and API hashes before generating bindings on the matching hosts. Review the generated changes and record their SHA256 values in the binding baseline. Extract the official assemblies into a separate contract profile and compare the public signatures and expected behavior with the previous commit.

```powershell
python -B eng/pinvoke/compare_versions.py 1546ac1 artifacts/upgrade/diff.json
python -B tests/Switch/test_upgrade.py
```

Use separate worktrees, feeds, package caches, publish directories and browser profiles for the baseline, upgrade, rollback and final rebuild. Restore the whole source tree on rollback, including the lock and helper. Run candidate CI on each tree and repeat the [business check](../tests/Switch/README.md#business-application) against each Windows feed. Retain the original profiles separately if the cache format changed.

Extract each run's artifacts by name under its own directory and copy the three JSON files from `shared-comparison` to that directory's root. Fetch the four commits locally. In the command below, A through D are the run directories in execution order. The optional business arguments point to the four local reports in the same order.

```powershell
python -B eng/pinvoke/verify_upgrade.py A B C D --business A/business.json B/business.json C/business.json D/business.json --output upgrade.json
```

The verifier checks source tree equality for both rebuilds, validates archived JSON digests, compares native and managed package identities with each commit and reports observed Windows behavior changes. A changed public signature or behavior requires review before sharing a profile. The report distinguishes frozen plugin reuse from rebuilding a consumer.

## Official inputs and contracts

Run the following commands on Windows x64 in PowerShell 7. Choose an empty archive directory for a fresh download. The [lock](../eng/pinvoke/versions.lock.json) covers the four official .NETCore packages, CEF runtime and native package, source archive, signing key and platform distributions. Add `-DistributionRoot artifacts/cef-cache` to check all three downloaded CEF distribution archives.

```powershell
pwsh ./eng/pinvoke/verify-inputs.ps1 -ArchiveRoot artifacts/official-inputs
pwsh ./eng/pinvoke/export-official.ps1
pwsh ./eng/pinvoke/verify-official-contracts.ps1
pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke -NuGetSource "$PWD/artifacts/official-inputs"
pwsh ./eng/pinvoke/run-official.ps1 -Mode Measure -NuGetSource "$PWD/artifacts/official-inputs"
```

Extraction writes package-qualified paths to `artifacts/official-assets/assets.json`. The contract check builds the extractor, regenerates metadata and inventory twice, and verifies both against the [committed profile](../contracts/158.0.70/). See [desktop fixtures](../tests/Switch/README.md#official-baselines) for isolated repeat runs, plugin checks and performance evidence.

On each matching host, set `$rid` to `win-x64`, `linux-x64` or `osx-arm64` and run the [Common inspection](runtime-binding.md#facade-binding). The restricted extraction writes only the two managed implementations.

```powershell
pwsh ./eng/pinvoke/export-official.ps1 -CommonOnly
dotnet run --project tools/ContractExtractor -c Release -- --common $rid artifacts/common-assets (git rev-parse HEAD) "artifacts/common-$rid.json"
```

The CI workflow accepts `officialOnly` for an independent run. It uploads `common-<rid>` and `official-win-x64` artifacts. To compare downloaded reports, extract each Common artifact into its own named folder and run `python -B tests/Contracts/check_common.py (git rev-parse HEAD) common-win-x64/common.json common-linux-x64/common.json common-osx-arm64/common.json`. Missing, duplicate or mixed-commit reports fail the comparison.
