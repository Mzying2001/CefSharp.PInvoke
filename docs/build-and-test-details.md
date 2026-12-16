# Build and test details

See [Build and test](build-and-test.md) for prerequisites and commands.

## Development environment

Local builds and editors use the SDK selected by .NET. For an isolated SDK, prepend its installation directory to `PATH` and set `DOTNET_ROOT` for the CLI session. Keep project-specific runtime overrides out of Visual Studio so ServiceHub can use its private runtime. The [Visual Studio launcher](build-and-test.md#visual-studio) prepares the bindings and three control reference assemblies and prepares or reuses verified local demo packages.

## Build inputs and outputs

The build prepares the signed `net8.0` OffScreen control under `artifacts/runtime/<rid>/<configuration>/offscreen`. It checks the locked CefSharp archive and signing key, applies the edits in [the source manifest](../src/CefSharp.OffScreen/sources.json) in the intermediate directory and checks each resulting file hash before compilation. The output includes the upstream license and modification notice.

Windows and Linux builds publish the subprocess apphost. macOS assembles the host and helper app bundles. All three builds produce a net8.0 Runtime under `artifacts/runtime/<rid>/<configuration>/runtime/` and [verify its strong name](runtime-binding.md#runtime-build).

Projects under `src/` generate XML documentation and treat missing comments on externally visible APIs as compiler error `CS1591`. Write the comments in English and document platform limits and lifetime requirements where they affect callers.

## Package contents and validation

### Candidate feed

Each [staging run](build-and-test.md#cross-platform-candidate) produces a RID directory with the native package, managed inputs and a SHA256 manifest. Keep these inputs separate from local feeds. `candidate.py assemble` checks all three manifests and Runtime surfaces. Each runner checks the package list and SHA256 digests against `package-contract.json` before restore.

The Windows preview and cross-platform candidate packers inspect the finished NuGet archives before reporting success. The contract check validates the dependency versions, managed asset paths, original assembly hashes, public signatures and renderer protocol. Compare `package-contract.json` with the versioned contract when reviewing changes. The baseline covers the replacement API subset. New members can extend it after verification.

NuGet packages include XML documentation alongside the public assemblies built by this repository. The OffScreen package also includes the facade documentation beside the compile-time assembly, where IDEs can use it for IntelliSense.

### Deployment checks

Linux Release packages use `objcopy --strip-debug` on a copy of the verified `libcef.so` to stay within the [NuGet.org upload limit](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package#package-size-limits). Debug packages retain the original file. Packaging compares the ELF dynamic symbols and notes, including the build ID, and records both file hashes in the publish manifest.

On Windows, Packaging checks the desktop controls and console host in Debug and Release with the candidate feed. On Linux and macOS, it tests framework-dependent and self-contained consumers with `PublishSingleFile` both off and on. The single-file setting bundles managed code. Keep the published helper, native libraries, resources and macOS bundle layout intact. See `deployment-report.json` for mode-specific manifests and process reports. These consumers also run the shared browser scenario and record renderer and shutdown evidence.

### Failure and dependency checks

The full suite also runs isolated copies of the OffScreen deployment with a missing native library, missing helper, corrupt ICU data, wrong CEF API hash or incompatible renderer handshake. macOS checks a broken bundle signature separately. See `failure-report.json` and `failures/<case>/diagnostic.log`. A crash, timeout or surviving helper fails the test. On Windows the consumer waits for the main frame V8 context before evaluating JavaScript. The failure runner checks for surviving child processes before removing the copy. macOS process reports record the application path alongside the system process lookup.

`conflict-report.json` covers direct and transitive conflicts, a corrected dependency, and a wrong RID. Windows also checks direct and transitive official Common dependencies, missing or conflicting Native packages, version mismatches, shared controls and a library without a RID. See [dependency compatibility](support.md#dependency-compatibility).

## Verification reports

The [console host probe](build-and-test.md#build) checks the loaded Common, Runtime, Hosting and control hashes, exception propagation, the renderer handshake, 1× and 2× rendering, PNG pixels and shutdown. Reports are under `artifacts/runtime/<rid>/offscreen-host/`. [Three-platform verification](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49195199974) covers the source-built control with both original Common assemblies. The Linux source probe uses a managed helper with the sandbox disabled. Package sandbox verification runs separately.

CI runs Packaging on fresh runners. Each entry restores from the same eight packages into an isolated cache and runs from outside the publish directory. Inspect `artifacts/runtime/<rid>/packaging/<run>/` for publish manifests, loaded modules, file attributes and process reports. CI compares five executions of the same business DLL against the official Windows baseline for both source and package builds.

## Performance measurements

On Linux, `python3 -B eng/pinvoke/verify_linux_integration.py --stability-only --performance` runs the [performance checks](build-and-test.md#performance) directly. Omit `-Performance` from the standalone Stability suite for the additional sandbox checks.

Inspect `artifacts/<rid>/integration/<run>/performance.json` and the [lifecycle journals](offscreen-verification.md#lifecycle-measurements). Each host reports cold and warm first paint, CPU, allocation and working set trends. Compare warm RSS with managed heap samples after forced collections, callback roots, CEF logs and native diagnostics before attributing a rise to a leak. The [Windows comparison](../tests/Switch/README.md#official-baselines) uses official CefSharp measured in the same WPF pair. Performance differences are informational. Real-time antivirus protection such as Microsoft Defender can delay CEF child process startup and increase cold first paint times. All hosts require complete journals, successful shutdown and clean helper exit.

For the separate WPF repeatability check, set up [`@source`](build-and-test.md#package-verification) and use a fresh output directory on Windows. Run `& ./eng/pinvoke/measure-wpf.ps1 -Repeatability -OutputRoot artifacts/diagnostics/wpf-series @source`. Keep the environment and DPI consistent within each pair. The report includes all three pairs and compares the arithmetic means of their metrics. See [replaying the measurements](../tests/Switch/README.md#official-baselines).

## CI workflows and candidate evidence

To reproduce the Runtime checks in [CI](../.github/workflows/ci.yml), dispatch the workflow with `runtimeOnly` enabled and both `officialOnly` and `candidate` disabled. It runs Debug and Release builds, Abi, Contracts and Integration on each RID, WindowsControls on Windows and the console host on all platforms. Enable `candidate` as well for shared-feed assembly, package verification and Windows switching. For official baselines, enable only `officialOnly`.

Full CI records runner metadata and available diagnostic paths in each `environment-*` artifact. Scheduled and full manual candidate runs check all three package matrices against the host reports and archive `release-verification.json` in `shared-comparison`. The report records the tested macOS configuration under `macOSPreview` and unverified distribution scenarios under `deferred`. This check does not publish packages.

For [candidate replay](build-and-test.md#candidate-verification), preserve all paths listed in `release-verification.json`. The verifier checks the commit, working contract inputs and report hashes. Interactive reviews and the three paired WPF measurements run separately.

## Official baselines and contracts

Regenerate official metadata independently of the replacement assembly. The [lock](../eng/pinvoke/versions.lock.json) covers the four official .NETCore packages, CEF runtime and native package, source archive, signing key and platform distributions.

Extraction writes package-qualified paths to `artifacts/official-assets/assets.json`. The contract check builds the extractor, regenerates metadata and inventory twice, and verifies both against the [committed profile](../contracts/158.0.70/). See [desktop fixtures](../tests/Switch/README.md#official-baselines) for isolated repeat runs, plugin checks and performance evidence.

`export-official.ps1 -CommonOnly` writes only the two managed implementations.

The CI workflow accepts `officialOnly` for an independent run. It uploads `common-<rid>` and `official-win-x64` artifacts. To compare downloaded reports, extract each Common artifact into its own named folder and run `python -B tests/Contracts/check_common.py (git rev-parse HEAD) common-win-x64/common.json common-linux-x64/common.json common-osx-arm64/common.json`. Missing, duplicate or mixed-commit reports fail the comparison.
