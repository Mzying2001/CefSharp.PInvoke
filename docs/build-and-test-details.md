# Build and test details

Start with [Build and test](build-and-test.md) for local builds and tests. Use the same [PowerShell setup](build-and-test.md#prerequisites) on each host to define `$rid` and `$python`.

- [Stage a candidate](#cross-platform-candidate) or [verify packages from CI](#package-verification).
- [Choose verification options](#verification-options), [replay API coverage](#api-behavior-evidence) or [measure performance](#performance-measurements).
- [Verify CI evidence](#candidate-verification) or [regenerate official contracts](#official-baselines-and-contracts).

## Development environment

Local builds and editors use the SDK selected by .NET. For an isolated SDK, prepend its installation directory to `PATH` and set `DOTNET_ROOT` for the CLI session. Keep project-specific runtime overrides out of Visual Studio so ServiceHub can use its private runtime.

The [Visual Studio launcher](build-and-test.md#visual-studio) (`.\open-vs.bat` or `pwsh ./open-vs.ps1 -Rid $rid`) prepares the bindings, three control reference assemblies and local demo packages. For command-line builds, build individual projects.

### Demo packages

The launcher and the package preparation script default to Debug packages with embedded Runtime symbols. They reuse verified packages until the product version or requested package configuration changes. Switching the solution configuration in Visual Studio does not switch packages.

| Task | `.\open-vs.bat` | `pwsh ./eng/pinvoke/prepare-demo-packages.ps1 -Rid $rid` |
| --- | --- | --- |
| Use optimized packages | `-DemoPackageConfiguration Release` | `-Configuration Release` |
| Rebuild after changing the Runtime or deployment targets | `-RefreshDemoPackages` | `-Refresh` |

## Build inputs and outputs

The build prepares the signed `net8.0` OffScreen control under `artifacts/runtime/<rid>/<configuration>/offscreen`. It checks the locked CefSharp archive and signing key, applies the edits in [the source manifest](../src/CefSharp.OffScreen/sources.json) in the intermediate directory and checks each resulting file hash before compilation. The output includes the upstream license and modification notice.

Windows and Linux builds publish the subprocess apphost. macOS assembles the host and helper app bundles. All builds produce a net8.0 Runtime under `artifacts/runtime/<rid>/<configuration>/runtime/` and [verify its strong name](runtime-binding.md#runtime-build).

Projects under `src/` generate XML documentation and treat missing comments on externally visible APIs as compiler error `CS1591`. Write the comments in English and document platform limits and lifetime requirements where they affect callers.

## Package contents and validation

### Cross-platform candidate

[Build Release](build-and-test.md#build) at the same commit on all six targets. Use one unique version across hosts (replace the example suffix) and an unused output root per host.

```powershell
. ./eng/pinvoke/runtime-inputs.ps1
$base = (Get-PInvokeVersion).Split('-')[0]
$version = "$base-candidate.123.1"
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -CandidateVersion $version -OutputRoot artifacts/staging
```

To stage the locked product version instead, set `$version = Get-PInvokeVersion` and replace `-CandidateVersion $version` with `-Product` on every host. Use fresh staging and feed directories. The same assembly command below builds the local feed. CI evidence still requires a unique candidate version.

Collect the six `artifacts/staging/<rid>` directories under `artifacts/inputs` on one host at that commit. Assemble the [eleven-package feed](#candidate-feed) in a fresh directory and build the shared business DLL once.

```powershell
& $python -B eng/pinvoke/candidate.py assemble artifacts/inputs artifacts/candidate $version Release
. ./eng/pinvoke/runtime-inputs.ps1
Initialize-RuntimeInputs
Invoke-Dotnet build tests/Integration/SharedOffScreen -c Release -o artifacts/shared
# Distribute only SharedOffScreen.dll to verification hosts.
```

### Package verification

Copy `artifacts/candidate` (including `package-contract.json`) and `artifacts/shared/SharedOffScreen.dll` to each host. Alternatively, extract `candidate-feed` and `business` from the same CI run into `artifacts/candidate` and `artifacts/shared` respectively.

```powershell
$env:CefSharedOffScreen = (Resolve-Path artifacts/shared/SharedOffScreen.dll).Path
$source = @{ PackageFeed = 'artifacts/candidate/feed'; PackageManifest = 'artifacts/candidate/package-contract.json' }
& ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Packaging @source
if ($IsWindows) {
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Switch @source
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite WindowsControls @source
    & ./eng/pinvoke/prepare-demo-packages.ps1 -Rid $rid @source
}
```

### Candidate feed

Each staging run produces a RID directory with the native package, managed inputs and a SHA256 manifest. Keep these inputs separate from local feeds. `candidate.py assemble` checks all six manifests and Runtime surfaces. Each runner checks the package list and SHA256 digests against `package-contract.json` before restore.

The Windows preview and cross-platform candidate packers inspect the finished NuGet archives before reporting success. The contract check validates the dependency versions, managed asset paths, original assembly hashes, public signatures and renderer protocol. Compare `package-contract.json` with the versioned contract when reviewing changes. The baseline covers the replacement API subset. New members can extend it after verification.

NuGet packages include XML documentation alongside the public assemblies built by this repository. The OffScreen package also includes the facade documentation beside the compile-time assembly, where IDEs can use it for IntelliSense.

### Deployment checks

Linux Release packages use `objcopy --strip-debug` on a copy of the verified `libcef.so` to stay within the [NuGet.org upload limit](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package#package-size-limits). Debug packages retain the original file. Packaging compares the ELF dynamic symbols and notes, including the build ID, and records both file hashes in the publish manifest.

On Windows, Packaging checks the desktop controls and console host in Debug and Release with the candidate feed. On Linux and macOS, it tests framework-dependent and self-contained consumers with `PublishSingleFile` both off and on. The single-file setting bundles managed code. Keep the published helper, native libraries, resources and macOS bundle layout intact. See `deployment-report.json` for mode-specific manifests and process reports. These consumers also run the shared browser scenario and record renderer and shutdown evidence.

### Failure and dependency checks

The full suite also runs isolated copies of the OffScreen deployment with a missing native library, missing helper, corrupt ICU data, wrong CEF API hash or incompatible renderer handshake. macOS checks a broken bundle signature separately. See `failure-report.json` and `failures/<case>/diagnostic.log`. A crash, timeout or surviving helper fails the test. On Windows the consumer waits for the main frame V8 context before evaluating JavaScript. The failure runner checks for surviving child processes before removing the copy. macOS process reports record the application path alongside the system process lookup.

`conflict-report.json` covers direct and transitive conflicts, a corrected dependency, and a wrong RID. Windows also checks direct and transitive official Common dependencies, missing or conflicting Native packages, version mismatches, shared controls and a library without a RID. See [dependency compatibility](support.md#dependency-compatibility).

## Verification options

| Option | Suite | When to use it |
| --- | --- | --- |
| `-PackagingSmoke` | `Packaging` | Run the default deployment and provider checks used by pull requests. |
| `-Performance` | `Stability` | Add [ten-minute stress and performance checks](#performance-measurements). |
| `-Stability` | `Integration` | Include the stability checks in a local integration run. |
| `-ExcludeGui` | `Integration` | Match [CI](../.github/workflows/ci.yml), which runs `Gui` separately. Use without `-Stability` or `-AutomatedDrag`. |
| `-Interactive` | `Gui` | Perform [manual checks](../tests/Gui/README.md#interactive-review) on Windows or macOS. |
| `-AutomatedDrag` | `Gui`, `Integration` | [Drag a real macOS title bar](../tests/Gui/README.md#automated-macos-drag) without `-Interactive`. |
| `-Control` | `Switch` | Limit the run to `Wpf`, `WinForms` or `OffScreen`. |

## Verification reports

The [console host probe](build-and-test.md#build) checks the loaded Common, Runtime, managed subprocess bridge and control hashes, exception propagation, the renderer handshake, 1× and 2× rendering, PNG pixels and shutdown. Reports are under `artifacts/runtime/<rid>/offscreen-host/`. [Three-platform verification](offscreen-verification.md#recorded-verification-runs) covers the source-built control with both original Common assemblies. The Linux source probe uses a managed helper with the sandbox disabled. Package sandbox verification runs separately.

CI runs Packaging on fresh runners. Each entry restores from the same eleven packages into an isolated cache and runs from outside the publish directory. Inspect `artifacts/runtime/<rid>/packaging/<run>/` for publish manifests, loaded modules, file attributes and process reports. CI compares twelve executions of the same business DLL against the official Windows baseline for both source and package builds.

## API behavior evidence

Use the CI SDK to [run the suites](build-and-test.md#test). Run `Contracts` on each RID and `WindowsControls` on Windows. Each control creates 54 browsers for settings comparisons and two more for control and input probes.

- **Windows** Set `CEF_PINVOKE_TEST_PRINT_DIALOG=1` on a disposable desktop before testing native print cancellation. Full WPF clipboard, source viewer and print checks require a GitHub-hosted Windows desktop.
- **Linux** Permission checks require `xvfb-run` and `xauth` in addition to the display-free run.
- **macOS** The source host uses `CEF_PINVOKE_TEST_PRINT_PANEL=1` to detect and cancel a new AppKit print panel.

### Replay coverage locally

Check out the tested commit. From the same CI run, extract the six `runtime-contracts-*` artifacts into separate folders under `artifacts/reports/contracts` and `source-comparison` into `artifacts/reports`.

```powershell
& $python -B tests/Contracts/behavior_coverage.py artifacts/reports (git rev-parse HEAD)
```

Run the negative tests without starting CEF.

```powershell
& $python -B tests/Contracts/test_behavior_coverage.py
& $python -B tests/Integration/SharedOffScreen/test_comparison.py
```

### Contract inventory and public data

On each RID, `Contracts` writes `member-inventory.json`, `member-links.json` and `runtime-findings.json` beside `runtime-binding.json`. Each record identifies the reference asset and token. The inventory links decoded method signatures to implementations, call sites and candidate scenarios. Check direct exceptions and declaration differences against `runtime-method-gaps.json` and unresolved references against `runtime-gaps.json`. Review static candidates before classifying them as defects.

On Windows, `Contracts` also writes `public-data/` in the run directory. The coverage report checks the commit, RID, asset, reference digest, token and signature when joining `paths.json` to the inventory. The `windows` field in each declaration holds static evidence and links to indexed records in `roundtrip.json` and `protocol.json`. Accessor rows point to the host results of the owning property or event. A method with no observed path still needs review. Its static paths follow managed calls, async state machines and interface links. Reflection and dynamic dispatch can hide additional paths. Inspect `roundtrip.json` for enum values, serialized inputs and load failures. Non-null sample properties record public getter tokens. Writable properties also record the setter after changing the value, restoring it and comparing the serialized object. Only linked properties and accessors receive data evidence. The design-time WinForms designer needs Microsoft.DotNet.DesignTools.Server, which the runtime deployment omits.

For each enum, `windows.enumValues` links its type and storage field to the numeric round trips. The comparison decodes the reference constants using their signedness. `windows.invocation` identifies default constructors and individual event accessors. Proxy subscriptions establish registration and removal only. When Visual Studio supplies the design server, the separate STA fixture records the WinForms designer's property filtering and caption bounds in `designer.json`.

The contract tests also compare public constants, enum storage and ordered instance fields on types with layout metadata across the five locked managed reference and implementation pairs.

The Windows managed comparison records property changes and restoration on independent instances in `models.json`. The `domains.json` checks cover generated DevTools client construction and per-client caching. `constants.json` links reflected literals to the reference bytes. The coverage report keeps these results separate from Chromium protocol observations.

### Additional Windows model checks

Use disposable copies of the official and replacement Windows app directories with their own CEF files. Set `$officialApp` and `$replacementApp` to these copies. Set `$controls` to the matching control run directory containing `official-results/managed.json` and `results/managed.json`, `$roundtrip` to `public-data/roundtrip.json`, `$declarations` to `behavior-coverage.declarations.json` and `$out` to a writable directory. Run each probe in a separate process.

```powershell
$project = 'tests/Contracts/PublicData'
dotnet build $project -c Release
if ($LASTEXITCODE) { throw 'Probe build failed' }
foreach ($side in 'official', 'replacement') {
    $app = if ($side -eq 'official') { $officialApp } else { $replacementApp }
    foreach ($probe in 'wire', 'event-stream', 'settings', 'launch-settings', 'structs', 'resources', 'callbacks', 'values', 'fields', 'domain-data', 'binding-members', 'message-binding') {
        $name = $probe.Replace('launch-settings', 'launch').Replace('message-binding', 'binding')
        [string[]]$extra = if ($probe -in 'wire', 'event-stream') { @($roundtrip) } else { @() }
        dotnet "$project/bin/Release/net8.0-windows/PublicData.dll" "--$probe" $app @extra "$out/$name-$side.json"
        if ($LASTEXITCODE) { throw "$probe failed for $side" }
    }
    foreach ($file in 'PublicData.exe', 'PublicData.dll', 'PublicData.runtimeconfig.json') {
        Copy-Item "$project/bin/Release/net8.0-windows/$file" $app
    }
    foreach ($kind in 'OffScreen', 'WinForms', 'Wpf', 'Wpf.HwndHost') {
        $target = Join-Path (Resolve-Path $out) "views-$kind-$side.json"
        $process = Start-Process "$app/PublicData.exe" -WorkingDirectory $app -ArgumentList "--views $kind `"$target`"" -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode) { throw "$kind navigation failed for $side" }
    }
    foreach ($layer in 'facade', 'runtime') {
        foreach ($mode in 'default', 'checked', 'app', 'handler', 'async', 'external', 'loop') {
            if ($layer -eq 'runtime' -and $mode -eq 'async') { continue }
            $target = Join-Path (Resolve-Path $out) "globals-$layer-$mode-$side.json"
            $process = Start-Process "$app/PublicData.exe" -WorkingDirectory $app -ArgumentList "--globals $layer $mode `"$target`"" -WindowStyle Hidden -PassThru -Wait
            if ($process.ExitCode) { throw "$layer $mode failed for $side" }
        }
    }
    foreach ($probe in 'controls', 'payloads', 'objects', 'utilities', 'callbacks-fluent', 'native-windows', 'delegates', 'render-handlers', 'managed-utilities', 'managed-contracts') {
        $target = Join-Path (Resolve-Path $out) "$probe-$side.json"
        $process = Start-Process "$app/PublicData.exe" -WorkingDirectory $app -ArgumentList "--$probe `"$target`"" -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode) { throw "$probe failed for $side" }
    }
}
```

The managed utility probe exercises command-line parsing, settings freeze guards, time conversion and sequential and concurrent JavaScript invocation completion. The browser extension dispatch probe checks parameters, frame disposal, resource registration and guard failures at the interface boundary. The request context probe reads back proxy preferences on the CEF UI thread, resolves localhost and loads an OWIN response through an isolated context. The OffScreen lifecycle probe checks HtmlString navigation and explicit disposal, waits for creation and paint, reads popup geometry before exercising both disposal overloads within the callback, and verifies JavaScript binding notifications and unsubscription. The desktop input probe checks native structure layout, WPF drag data, drag effect mapping and both popup transforms, and WinForms focus traversal.

The Runtime cleanup probe loads a registered scheme, checks the command-line user agent and exercises UI-thread guards and explicit wrapper disposal. It uses short and long weak references across two collections to compare CLR finalization for nine Runtime wrapper types against explicitly disposed controls. It checks assembly metadata, subprocess switches, native library location, cookie decorator readiness and forwarding, and parent monitor exit in isolated child processes. Separate finalizer checks release the native adapter root through its protected disposal hook, collect borrowed popup copies inside the callback, and release child adapters before collecting unhosted WPF and OffScreen controls. The SelfHost probe starts the application itself as a child, reads the page title through JavaScript and verifies the main process return value, renderer exit code and utility return code. The Windows Native package supplies the managed bridge beside CefSharp.Core. For source slots, build `src/Backend.SelfHost` and copy its `CefSharp.BrowserSubprocess.Core.dll` to the replacement slot only.

The managed contract probe covers enum JSON conversion, callback byte layout, model binding and Windows dependency diagnostics. The folder scheme probe verifies the default document, binary download, missing-file response and resource handling decisions. The desktop control state probe checks explicit request contexts, WPF dependency properties, cleanup element subscriptions and view geometry using simulated DPI changes.

The stylus probe needs an unobscured Windows desktop. It injects a system pen into a WPF window, verifies capture and release, and compares page pointer coordinates with the stylus points forwarded by the control. Synthetic tablet coordinates can differ from the window-relative cursor position. A second stroke checks handler removal.

The WPF keyboard probe verifies page input from the modern and legacy handlers, IME hook lifetime, composition geometry and candidate positioning in a private IME context. It checks managed mouse input against page events, capture release, dispatcher shutdown after unregistration and keyboard traversal in HwndHost. The press preceding the managed button release comes from CEF. An unhosted WPF control checks drag data cloning and forwards a synthetic accelerated paint notification to a managed handler. The separate GPU comparison checks actual textures. The desktop popup probe verifies WinForms and WPF popup cancellation, address and loading callbacks, and teardown under an actual host. The WinForms window probe checks HtmlString navigation, browser and renderer HWND lifetime, explicit Runtime adapter resizing, managed tooltip updates, native message hooks and both docked DevTools entry points. It checks focus and blur in page listeners and observes the parent hook dispatching a test WM_MOVE to subscribers, including unsubscription and HWND release. The handler lifetime probe verifies browser-process initialization and disposal, in-memory resource routing and resource request cleanup. A real browser request exercises the OWIN handler constructor and legacy status, headers and body handling. An aborted request calls the legacy cancellation callback before response headers. The probe also checks managed audio disposal, the focus guard, post body encoding and task timeout behavior. The WPF renderer probe uses an integrated message loop to exercise the direct, byte-array and composition bitmap handlers. It also verifies the view and popup interop bitmap mappings and pixel data. The WPF control lifecycle checks page visibility, template rendering, native zoom, virtual keyboard callback delivery, routed touch coordinates and native child window teardown. The WPF constructor fixtures navigate through independent browsers created with a native source and the experimental touch control. A page style change verifies the actual paint buffer, and the tooltip test waits for the rendered text and dismissal. The comparison records input hashes and links the paired observations to 3,061 pending declarations in `observations.json`. It leaves the source classifications and browser protocol counts unchanged. Serialization checks cover 9,198 records across 838 types. With DataContract JSON, nested objects in `JavascriptResponse.Result` and `JavascriptProperty.PropertyValue` lose their fields in both implementations.

Settings checks compare 290 observations, including the expected subprocess path for each deployment. Additional checks cover launch switches, global state restoration, geometry, navigation results, stream ownership, callback disposal and task timeouts.

Keep `protocol.json` beside `roundtrip.json`. The stream probe delivers 224 fixed events through the client observer, compares the resulting objects and checks that unsubscribed handlers stay silent. The `injectedEvents` index separates these observations from browser-generated events. The DevTools data probe also checks request and response headers, observer disposal, entity conversion and serialized exceptions. It injects event streams into the observer to check typed and raw delivery, malformed JSON and unsubscription. Both implementations throw `NotImplementedException` for the protected `ToBase64String(byte[][])` overload. The single-array overload encodes the supplied bytes.

The global probe runs each initialization overload and the external message pump in separate processes. It checks callback thread identity and shutdown. The crash key call checks invocation only when reporting is disabled. In a separate Windows run, the official runtime exited with `0x80000003` during shutdown after `QuitMessageLoop`. The replacement exited normally. For the paired internal loop test, both runtimes dispatch the delayed task on the initializing STA, return from `RunMessageLoop` and exit cleanly with `ShutdownWithoutChecks`. This avoids the additional pump in the official checked shutdown path.

The staged checks initialize CEF and exercise 73 handler properties and 41 event subscriptions across WinForms, WPF, WPF HwndHost and OffScreen. Separate navigation tests observe 40 events across the four controls, including script messages and missing-file errors. The command checks exercise getter identity and query availability. They do not execute the commands. The delegate checks cover synchronous invocation, including reference parameters. The legacy asynchronous delegate methods throw `PlatformNotSupportedException` on both runtimes. The callback checks use controlled inputs to exercise fluent delegates, download paths, stream filtering and application settings. The utility checks cover pending tasks, thread initialization, HTML encoding, resource registration and local cookie timestamps. The renderer checks feed separate view and popup pixels into OffScreen and WPF paint callbacks, verify buffer copies and test disposal. The OffScreen check verifies that the renderer and both bitmap buffers share the same synchronization object. The native window probe checks focus, child placement, style, bounded memory copies and a bitmap snapshot. It also checks that `WindowInfo.Create` returns independent Runtime wrappers with default values, configures them with a live HWND in child and windowless modes, and accepts repeated disposal. The object checks verify window bounds, wrapper disposal, request context constructors, shared storage, completion callbacks and preference changes. The URL request probe exercises `Dispose(bool)` on the originating CEF UI thread after completing a loopback request. A subsequent status read throws `NullReferenceException` on the official runtime and `ObjectDisposedException` on the replacement. The comparator checks both observed exceptions. The payload checks compare drag clones, request headers and encoded uploads. Both runtimes retain the first materialized `PostData` after reassignment and keep a cached `Elements` list after `RemoveElements()`. A fresh request verifies that the underlying upload was cleared.

For the additional Windows OffScreen protocol comparison, build once against the official staged assemblies. Run the same probe DLL in both disposable copies. For `--live-events`, use a Python environment with `aioquic==1.10.0` installed and `python` on PATH. The embedded HTTP/3 fixture runs in a child process and binds only to IPv4 loopback.

```powershell
dotnet build $project -c Release "-p:ProtocolInputs=$officialApp"
if ($LASTEXITCODE) { throw 'Live probe build failed' }
foreach ($side in 'official', 'replacement') {
    $app = if ($side -eq 'official') { $officialApp } else { $replacementApp }
    foreach ($file in 'PublicData.exe', 'PublicData.dll', 'PublicData.runtimeconfig.json') {
        Copy-Item "$project/bin/Release/net8.0-windows/$file" $app
    }
    foreach ($probe in 'self-host', 'stylus', 'live-protocol', 'live-events', 'socket-target', 'bluetooth-target', 'live-storage', 'live-document', 'extensions', 'url-requests', 'accessibility', 'host-control', 'desktop-popup', 'winforms-window', 'extension-dispatch', 'request-context', 'offscreen-lifecycle', 'desktop-input-data', 'runtime-cleanup', 'handler-lifetime', 'folder-download', 'desktop-control-state', 'wpf-keyboard') {
        $name = if ($probe -eq 'live-protocol') { 'live' } else { $probe }
        $target = Join-Path (Resolve-Path $out) "$name-$side.json"
        $process = Start-Process "$app/PublicData.exe" -WorkingDirectory $app -ArgumentList "--$probe `"$target`"" -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode) { throw "$probe failed for $side" }
    }
}
python -B "$project/compare_bluetooth_target.py" $out
if ($LASTEXITCODE) { throw 'Bluetooth target comparison failed' }
python -B "$project/compare_socket_target.py" $out
if ($LASTEXITCODE) { throw 'Socket target comparison failed' }
python -B "$project/compare_live_protocol.py" $out $declarations
if ($LASTEXITCODE) { throw 'Live comparison failed' }
python -B "$project/compare_observations.py" $out $declarations $controls
if ($LASTEXITCODE) { throw 'Observation comparison failed' }
```

The `--bluetooth-target` probe connects to a simulated battery service. The Chrome page selects the device and reads its level and description. The browser endpoint supplies the GATT connection, discovery, characteristic and descriptor operations. The probe forwards them to a separate typed client and checks the page receives both expected bytes. This adds three supplemental event types outside the direct observer counts.

The separate `--socket-target` probe loads a temporary Chrome app with loopback-only socket permissions. Its app target has a separate debugging connection. The probe forwards live WebSocket parameters to a CefSharp client and checks TCP and UDP echo data, identifiers, closure, a refused TCP connection and a denied UDP bind. These 12 event types stay outside the native observer counts. The probe does not test multicast membership.

The socket, Bluetooth, live event and storage probes run CEF in a child process so the parent can remove the temporary profile after Chromium releases its files. The socket probe gives the app a unique name and removes its own Windows Start menu shortcut on success or failure. It removes the Chromium Apps folder only if the folder was absent before the run and is empty afterward.

The desktop popup probe opens and cancels real WinForms and WPF popups. It checks that each popup reports its address and loading state to the handler and that the parent retains its address. WinForms also checks popup frame start, console message delivery and a load error for a missing local file. Managed status checks distinguish the empty explicit interface implementation from the protected handler that routes the popup message.

The WinForms host probe checks window sizing, message hook cleanup and navigation through a real browser. A fixture forwards real OffScreen events to the host control.

The WPF accessibility probe feeds fixed layout and focus data into the accessibility handler. It checks node relationships, focus, documented defaults, screen coordinates, removal and reinsertion. It also replaces the accessibility peer and verifies that new tree updates reach it while the previous peer retains its earlier tree. The browser exposes the replacement peer, and the experimental TabControl peer exposes the selected tab’s content after each selection change.

The URL request probe serves a fixed response over loopback and checks four creation paths with default and explicit request contexts. Short and long weak references distinguish finalization of completed Runtime requests from explicit disposal. Extension checks exercise real scripts, navigation cancellation, selector timeout, zoom, cookies, preferences, PDF output, document updates and raw protocol calls.

The 632 distinct live command declarations include 497 typed returns, 132 matching protocol rejections and three shared decoding failures. Both clients raise `JsonException` on nested arrays from `DOM.getContentQuads`, `DOMStorage.getDOMStorageItems` and `DOMSnapshot.captureSnapshot`. The document probe reads back complete stylesheets after editing media queries, keyframes, registered properties, container queries, supports conditions and scopes. It verifies DOM and CSS changes, viewport emulation, file selection, accessibility children, runtime inspection, profiler sampling and input delivery in the browser.

Debugger checks search fixture source, install breakpoints, read a paused frame local, and resume the script. DOM mutation and click listener breakpoints interrupt the expected page operation. After removal, the operation completes without pausing. Animation controls verify the timing and identity of a page animation. Heap profiling verifies tracking, snapshots and object lookup in the isolated fixture.

The loopback probe compares response data, cookie mutations, IndexedDB records, empty cache administration, storage-key clearing and quota reset. Page commands verify navigation, history traversal, reload, stylesheet content and search, and document replacement. The persistent storage profile uses a short temporary path on Windows. It also verifies Fetch request continuation, fulfillment, failure, challenge handling and streamed responses. The report links each request ID to the typed method and compares response fields, model types, error details and selected DOM values.

A separate Chrome-style window verifies the typed and raw replies to the open and close tab search commands. The same window displays a FedCM account chooser using an isolated loopback provider. The probe matches the account and dialog IDs and checks cancellation in the page.

The live event probe enables Bluetooth emulation through the temporary profile’s ephemeral loopback debugging endpoint. The Chrome page requests a device with user activation. The probe matches the empty device list and prompt ID, cancels the prompt through CefSharp and checks the page receives `NotFoundError`.

The live event probe uses SelfHost child processes. After the renderer crash and recovery checks, a private signal tells the test renderers to exit with code zero. Both the native and typed inspector events must report `Render process gone.`.

The event profile explicitly enables private verification tokens. Clearing the loopback issuer must deliver an empty update event while tracking is active. This checks notification delivery without issuing a token.

The profiler probe starts triggered coverage before navigation and matches the main document’s `DomContentLoaded` delta to a script ID, function range and single invocation. Empty paint notifications do not qualify.

The ad tagging fixture indexes a single image rule in the temporary profile. It binds a DOM node before assigning its loopback image URL and checks that both deliveries name that node and the image-only rule `ad-marker.svg$image`.

The compilation cache check requests eager compilation of an external loopback script, verifies its execution and matches the typed cache bytes to the raw event by SHA-256 within each process.

Enabling device-bound session tracking on a fresh profile yields an empty session list. Re-enabling after typed handler removal produces a second raw snapshot. The HTTPS fixture limits its certificate exception to a per-run public key. It receives a registration POST and returns malformed JSON. Both observers must identify the failed creation by event ID, site and `InvalidConfigJson`. Successful registration and refresh remain unverified. The reporting endpoint returns HTTP 503 so Chromium updates the original report’s attempt count. A truncated loopback signed exchange verifies that the typed network notification carries the raw request ID and header error. Successful signature validation remains untested.

Both Windows deployments return `-32601` for SmartCardEmulation report methods. The live event probe matches raw event bodies to typed callbacks for 182 DOM, stylesheet, runtime, debugger, animation, profiling, navigation and network events. These include runtime binding calls and exceptions, debugger pause and resume, iframe attachment and removal, document response data and inspector-blocked requests. The event probe also matches real shadow root and intercepted file chooser callbacks to raw node and frame identifiers. A second shadow root reaches the raw observer after the typed handler is removed. Lifecycle checks cover text edits, stylesheet removal, child context destruction and main-frame loading.

The loopback fixture also verifies fragment and full navigation, four local-storage mutations, a server-sent event and matching request and response header events. Fetch checks match the paused request ID to the authentication challenge, verify the page response and confirm handler removal on a separate request. Storage checks correlate bucket IDs with IndexedDB and cache writes, verify cached response bytes and deletion, and repeat writes after tracking stops. The service worker fixture checks registration and version IDs, stops and restarts the active worker, receives push and sync messages, captures a script error and verifies unregistration. Page, overlay, breakpoint and emulation checks compare typed and raw command results. Background sync registration is matched to the worker and storage key. All BluetoothEmulation methods return method-specific errors with code `-32601` on both deployments. Each leak detection command runs last in its own process. Both deployments report a leak detection failure with code `-32000`.

The WebSocket fixture checks the HTTP upgrade, text frames in both directions and clean closure against a single request ID. Screencast checks validate PNG dimensions, image bytes and frame acknowledgement.

Tracing checks cover a user timing mark, a memory dump and completion without data loss. An offline WebAudio graph verifies context, listener, node and parameter identifiers and connection changes. Removing the audio iframe verifies destruction of the context, listener, node and listener parameter. After removal of the typed context listener, the raw observer still receives the next context. Animation and profiler events verify changed timing, matching profile IDs, heap statistics and the snapshot header. The event comparison checks relationships between page, execution context, request, script, node and stylesheet identifiers within each deployment. Timing, process and heap measurements vary.

The localhost fixture checks both network resource overloads by metadata token, reads and closes each stream, and lists an origin-private directory.

The document fixture checks virtual time, synthetic gestures, manual and instrumentation pauses, debugger resumption and page closure. The event process enables experimental Web platform features for localhost WebMCP registration and matches tool calls to their responses. It checks browser download denial, worker session messages, media failures, dialogs, inspection, screenshot bounds and an unsuccessful prerender. The device metrics fixture checks a landscape lock at 90 degrees. The localhost token request reports missing issuer keys and zero tokens issued.

The WebTransport fixture pins a temporary certificate, waits for the HTTP/3 connection and checks the close code. All three lifecycle events must have the same transport ID and ordered timestamps. An HTTP/2 loopback navigation checks the 103 Early Hints preload link against the navigation request ID. The loopback server also checks an unsuccessful WebSocket handshake and generates a report-only CSP violation on a temporary HTTPS origin. The certificate callback matches both the local origin and the generated certificate. The isolated process shortens the reporting delay and checks that the attempt count increases for the same report ID. This check does not establish successful delivery.

The event probe checks the autofilled fields, intercepted drag data, resource cache hit and history restoration failure. It matches a renderer termination error with crash notifications, reloads the page and checks the title. The command probe verifies repaint after the GPU crash request and checks that the embedded browser is valid at the time Browser.close is acknowledged. The virtual authenticator fixture creates, signs, updates and deletes a localhost credential. Both deployments reject the nested byte array in AddCredential as an invalid binary parameter. Page checks correlate prefetch attempts with their rule and loader, match pseudo-element creation and removal, and verify heap snapshot completion. Capability checks include unavailable domains, absent identifiers and commands issued outside a debugger pause. These Windows observations supplement the cross-platform report.

### Reconcile the supplemental evidence

Set `$candidateAttempt` to the Actions attempt directory with the replayed declaration report and `$supplementalAttempt` to the directory containing the same-commit paired observations, original candidate feed and demo results. Copy the two WindowsControls reports to `$supplementalAttempt/windows-controls/official-results/managed.json` and `$supplementalAttempt/windows-controls/results/managed.json`. In each supplemental CSV, use the semicolon-delimited `记录索引` values from the corresponding `observations.json` link.

```powershell
python -B tests/Contracts/PublicData/verify_observation_index.py $candidateAttempt $supplementalAttempt "$out/verification-summary.json" --require-compatible
if ($LASTEXITCODE) { throw 'Evidence reconciliation or compatibility review failed' }
```

The summary checks the candidate manifest, binding results, the six host matrices and the declaration keys. Use `--declarations-only` to verify the declaration links, raw observation hashes and offsets while candidate jobs are pending. Both modes retain every declaration. `declarationsReviewed` requires linked evidence or a reviewed delivery limitation. Each limitation matches the reference assembly digest, exact member and evidence kind. Review new gaps against official CefSharp under the same conditions. Shared framework restrictions, missing fixture prerequisites and events neither side reproduced can be recorded without claiming successful delivery. `nativeCoverageComplete` tracks direct coverage separately.

For sign-off run the full check with `--require-compatible`. It writes the summary and exits unsuccessfully if `compatibilityAccepted` is false. Inspect `behaviorDifferences` and `unreviewedDelivery`. Omitting the flag allows diagnostic reports while differences remain open. Invalid evidence and failed paired comparisons still fail verification in either mode. A confirmed replacement defect or behavior difference blocks sign-off even when a delivery limitation applies.

### Managed and browser behavior

The [DevTools recording client](../tests/Contracts/PublicData/ProtocolProbe.cs) checks 634 methods with explicit arguments and optional defaults, successful and faulted tasks, and 224 event subscriptions and removals. See `protocol.json` for commands and parameter keys. These tests exercise the generated client independently of Chromium. Only browser observations count in the protocol coverage report.

Source suites run a separate managed subprocess probe. The desktop and console probes call [the managed subprocess entry point](runtime-binding.md#custom-managed-subprocesses) in their child processes. The fixture checks the renderer PID, WebKit initialization, callback thread, frame identity, V8 exception fields and release before recreation. It tests stale context rejection only on the replacement. Package smoke tests retain the default subprocess and sandbox configuration.

The DevTools lifecycle check registers two observers before the first protocol command, unregisters one twice and closes the target after a console event. Only the active observer may receive the event and one detach notification on the CEF UI thread for the original browser.

The shared frame fixture posts distinct bodies to the main document and a child, reacquires the frame after navigation and checks focus, selection and edit history. Each control tracks the child from creation through detachment and matches the old and new main frame identifiers across a cross-site navigation. On GitHub Actions it also replaces clipboard contents and invokes the system source viewer. Set `CEF_PINVOKE_TEST_DESKTOP_EFFECTS=1` on a disposable desktop to include these checks locally. The coverage report requires these observations. Windows and Linux compare the exported source with the selected frame. macOS compares the read-only text of the visible AppKit window with the selected frame and closes that window.

The Windows controls fixture compares `managed.json` in the two results directories. It exercises 17 event argument types and 74 methods on 19 handler classes with proxy inputs, including valid and invalid frames. These observations cover managed defaults. The report matches direct method invocations to implementation tokens, separately records interface dispatch and checks mutations of writable event properties. Native callback delivery needs separate browser assertions.

The Windows source comparison uses UI Automation to follow a WinForms button rename. It checks the native drop-down window before and after a move notification. During an OLE drag, the WinForms callback uses a unique key to find the live OffScreen source image in the same process. The WinForms page decodes its PNG export. This check makes no claim that native drop data contains an image.

The spelling check runs after the first DevTools attachment and observer removal. Each control types a word, requests a context menu and records `corrected` or `unmarked` under `process.probes.spelling`. Only a matching spelling marker followed by the exact replacement, including its trailing space, counts as a successful correction. Dictionary persistence is checked independently.

Set `CEF_PINVOKE_TEST_AUDIO_DISCONNECT=1` for the source audio error probe. During active capture the test identifies its dedicated audio utility by parent process, role and deployment path, then terminates that child. It requires an error on the same browser and non-silent samples on a second stream. Hosts without a matching utility retain a pending result. This fault injection runs only in the source comparison on CI.

`WindowsControls` compares child frame events, navigation history, focus and content retrieval with the official desktop implementation. Inspect `official-results/process.json` and `results/process.json` in the reported controls directory for the OffScreen settings, network and page probes. The shared fixture exercises task schedulers, delayed execution, global utilities, cross-origin fetches and a custom scheme page.

[ControlProbe](../tests/Integration/SharedOffScreen/ControlProbe.cs) uses two fresh controls to check creation, initial navigation, adapter services, resize and disposal. Inspect `control.event.*` for delivery and detachment and `control.handlerReplacement` for two rounds of native callbacks. WinForms verifies two titled links under the pointer with status and cursor notifications but no managed tooltip callback. Windowless hosts require that callback. The fixture uses a fake microphone to check permission grants, live and stopped audio tracks, and denial.

[ControlDialogs](../tests/Integration/SharedOffScreen/ControlDialogs.cs) checks ordered file selection, cancellation, prompt input, navigation approval, dialog closure and reset, and control disposal with unanswered requests. PDF checks require one page and a failed directory target. Headless Linux denies geolocation without a prompt. The source host and framework-dependent consumer each run a second process under Xvfb to check the geolocation prompt and dismissal. Inspect `process.probes.displayPermissions` in the Linux report.

[DownloadFixture](../tests/Integration/OffScreenHost/DownloadFixture.cs) checks link approval and denial, pauses a loopback transfer before releasing its second half, verifies the file name and SHA-256, and cancels a separate `StartDownload` transfer. The OffScreen host also closes with a deferred download.

The input checks compare key events, text, selection, pointer capture, touch coordinates and wheel scrolling. Windowless hosts commit, cancel and finish IME compositions. The native WinForms editor must stay unchanged by the same windowless IME calls. WPF exercises routed keyboard input, live and detached paint and virtual keyboard handlers, popup transforms with 96 and 144 DPI inputs and command effects. On hosted Windows runners each host calls `IBrowserHost.Print` and WPF also exercises its print command. The print test waits for a new native dialog in the browser process, cancels it and checks the page's `beforeprint` and `afterprint` events. Set `CEF_PINVOKE_TEST_PRINT_DIALOG=1` to include it locally. The coordinate cases do not replace interactive checks at both display scales.

[SettingsProbe](../tests/Integration/SharedOffScreen/SettingsProbe.cs) creates a fresh browser and memory-only request context for each input. Inspect `process.probes.settingsEffects` for OffScreen and `process.desktopSettings` for WPF and WinForms in each shared report. The [comparator](../eng/pinvoke/shared_offscreen.py) checks all 27 pairs against their controls and the corresponding official Windows observations. It compares glyph widths to local reference fonts, decodes background pixels and checks frame intervals separately from the HWND refresh rate. The clipboard probes cancel paste before insertion. Bubble checks record link hover, zoom, window handles and visible Windows surfaces in embedded hosts. They do not verify the appearance of standalone Chrome UI.

Separate Windows processes test the external pump against the official Runtime and the native loop on the replacement. The official 158.0.70 Runtime hit a native breakpoint during shutdown after its blocking loop returned. Each host terminates an isolated renderer and checks one termination notification. The same browser must navigate again, report a new render view and document, evaluate JavaScript and fetch the expected loopback response before recording `request.renderer`. The `cookie-restart-*` directories record separate write and read processes. The console host repeats the cookie restart check under `cookie-restart`.

The Windows fixture checks popup cancellation and handoff, native DevTools, find results, a one-page `search.pdf`, menu commands, file and script dialogs, drag events, shortcut handling, touch coordinates and audio packets. It uses a fake media source and rejects capture. Compare `wpfContracts` and `gui.checks.formsContracts` in the two `browser.json` files. The shared `drag.payload` and `drag.reset` checks cover cloning, file isolation and resetting empty file contents. Check the replacement `runtime.log` for zero callback roots after shutdown.

Each host runs the [network probe](../tests/Integration/SharedOffScreen/NetworkProbe.cs) in its own request context. Check `network.scheme` for factory precedence and the 404 after clearing, `network.request` for redirects, response bytes, cancellation and cookie filtering, and `network.resolve` for loopback and failed resolution. The probe blocks both the new tab and the unknown protocol and requires separate callbacks. Check `network.resource`, `network.close` and `network.filter` for deferred reads, range skipping, cancellation, repeated completion and filtered response bytes. The loopback checks exercise both credential decisions and explicit selection of no client certificate. Certificate rejection and acceptance each use a fresh browser and request context to isolate error-page navigation.

The shared controls check uncaught exceptions before enabling the DevTools Runtime domain because disabling it can clear V8 stack capture. Run the content size query after the first DevTools observer attaches. Check `renderer.context`, `binding.repository`, `binding.callback`, `binding.message`, `host.protocol` and `devtools.events` in the host assertions. The OffScreen `devtools.domains` check correlates frame and request IDs, DOM mutation, target discovery and typed console events. Each process records the implementation token and response ID or raw event name in `probes.domains`. Additional checks inspect version, heap usage, DOM counters, page history, layout and performance metrics. The Integration `script-lifecycle.json` report includes DevTools cancellation on close and evaluation after renderer replacement.

For non-interface entry points, follow [message loop initialization](../tests/Gui/WindowsControls/MessageLoops.cs), [control creation, script extensions and DisplayHandler dispatch](../tests/Gui/WindowsControls/Interactions.cs), [DevTools client creation and event arguments](../tests/Integration/SharedOffScreen/DevToolsProbe.cs) and [settings, time conversions and request wrappers](../tests/Integration/SharedOffScreen/ObjectContracts.cs). Compare `request.mutable` and `request.wrappers` in both desktop processes. The [frame POST](../tests/Integration/SharedOffScreen/Navigation.cs) checks the new payload after assignment while the getter still returns the original object.

### Rendering and lifecycle

WPF and OffScreen drag a canvas image, request 1× and 2× exports at the closest available scale, remove the representation and verify a cancelled drag in the page. The drop target checks event order and transferred text separately. CEF 158 limits the host drag source and target methods to windowless views. WinForms uses a native child HWND. This restriction does not establish coverage of image data or drag handler callbacks.

All control hosts check the loaded address, browser ID lookup and shared JavaScript repository in `control.identity`. The shared `control.lifetime` check keeps a browser open while closing two others from a loading callback via the CEF UI queue.

The `render.external` and `wpf.external` checks request an animation frame and inspect the expected pixel on the CEF UI thread. Each view checks screen notifications, invalidation, hidden and restored painting, and the transition from 160×120 to 192×120. The native WinForms child HWND has no corresponding windowless render handler. On Windows, compare `sharedTexture` and `wpfTexture` in both `browser.json` files. The probes open the borrowed D3D11 texture during the callback, compare its DXGI format and dirty bounds, then release the acquired references. Check `probes.texture` in the Windows console host’s `process.json` for the .NET 8 result. A `cpu` result verifies software fallback only. The ABI probe separately checks the borrowed texture handle, popup rectangle and callback cleanup.

### Behavior coverage reports

The CI `compare-controls` job checks the official Windows baseline and the per-RID host runs, then publishes `behavior-coverage` as JSON and Markdown. Before aggregation, each RID inventory must match the locked metadata for all 19,160 declarations, including tokens, signatures, constants and accessor relationships. The package lock supplies the expected hashes for the six reference assets.

| Report | What to check |
| --- | --- |
| `behavior-coverage.json` | Each interface has a host map. Each host needs assertions for all applicable members or the lifecycle assertion for a marker interface. |
| `behavior-coverage.declarations.json` | Review the six reference hashes, declaration groups, signatures, constants, accessor links and direct callers or implementations. Pending entries include declarations outside the interface comparison. |
| `behavior-coverage.outstanding.json` | Find missing, partial and pending interface members by host, including overload signatures, and Runtime findings by RID. |
| `behavior-coverage.devtools.json` | Compare locked reference and implementation declarations by domain and identify individually observed commands and events. |

## Performance measurements

Use an idle host. Windows needs a signed-in desktop, about 12 GiB per run and [`@source`](#package-verification) for the WPF comparison.

```powershell
if ($IsWindows) {
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Stability -Performance @source
} else {
    & ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Stability -Performance
}
```

On Linux, `python3 -B eng/pinvoke/verify_linux_integration.py --stability-only --performance` runs the performance checks directly. Omit `-Performance` from the standalone Stability suite for the additional sandbox checks.

Inspect `artifacts/<rid>/integration/<run>/performance.json` and the [lifecycle journals](offscreen-verification.md#lifecycle-measurements). Each host reports cold and warm first paint, CPU, allocation and working set trends. Compare warm RSS with managed heap samples after forced collections, callback roots, CEF logs and native diagnostics before attributing a rise to a leak. The [Windows comparison](../tests/Switch/README.md#official-baselines) uses official CefSharp measured in the same WPF pair. Performance differences are informational. Real-time antivirus protection such as Microsoft Defender can delay CEF child process startup and increase cold first paint times. All hosts require complete journals, successful shutdown and clean helper exit.

To rerun one host independently, select its RID in [Stability Tests](../.github/workflows/stability.yml). Full CI always runs the six-target matrix.

For the separate WPF repeatability check, set up [`@source`](#package-verification) and use a fresh output directory on Windows. Run `& ./eng/pinvoke/measure-wpf.ps1 -Rid $rid -Repeatability -OutputRoot artifacts/diagnostics/wpf-series @source`. Keep the environment and DPI consistent within each pair. The report includes all three pairs and compares the arithmetic means of their metrics. See [replaying the measurements](../tests/Switch/README.md#official-baselines).

## CI workflows and candidate evidence

To reproduce the Runtime checks in [CI](../.github/workflows/ci.yml), dispatch the workflow with `runtimeOnly` enabled and both `officialOnly` and `candidate` disabled. It runs Debug and Release builds, Abi, Contracts and Integration on each RID, WindowsControls on Windows and the console host on all platforms. Enable `candidate` as well for shared-feed assembly, package verification and Windows switching. For official baselines, enable only `officialOnly`. All macOS jobs, including GUI and stability checks, use the macOS 26 arm64 runner (`macos-26`).

Full CI records runner metadata and available diagnostic paths in each `environment-*` artifact. Scheduled and full manual candidate runs check all six package matrices against the host reports and archive `release-verification.json` in `shared-comparison`. The report records the tested macOS configuration under `macOSPreview` and unverified distribution scenarios under `deferred`. This check does not publish packages.

### Candidate verification

Run [CI](../.github/workflows/ci.yml) with `candidate` enabled and `runtimeOnly` and `officialOnly` disabled. The shared business build fixes the candidate version for all six RIDs. Rerunning failed jobs retains that version. A full rerun creates a new version.

Check out the tested commit. Extract each artifact under its own name in `artifacts/evidence`. Copy the JSON files from `shared-comparison` to the evidence root. Preserve the paths in `release-verification.json` and the original file bytes.

```powershell
& $python -B eng/pinvoke/verify_upgrade.py artifacts/evidence --output artifacts/verification.json
& $python -B tests/Switch/test_upgrade.py
& $python -B eng/pinvoke/compare_versions.py HEAD artifacts/diff.json
```

Optionally add `--business artifacts/business/business.json` to `verify_upgrade.py` for the [business application](../tests/Switch/README.md#business-application). Review local differences before updating baselines.

The verifier checks the commit, working contract inputs and report hashes. Interactive reviews and the three paired WPF measurements run separately.

Match the commit in `source-comparison`, `package-comparison` and `shared-comparison/host-verification.json`. Check the business DLL hash across both sets of runs. Compare the package digests, frozen plugin and restored phase in each Windows `switch-report.json` with `candidate-verification.json`. Check `desktopReview` separately from the automated result.

## Official baselines and contracts

Regenerate official metadata independently of the replacement assembly. The [lock](../eng/pinvoke/versions.lock.json) covers the four official .NETCore packages, CEF runtime and native package, source archive, signing key and platform distributions.

### Verify Windows inputs

On Windows x64 use an empty archive directory for a fresh download. Add `-DistributionRoot artifacts/cef-cache` to `verify-inputs.ps1` to check all six downloaded CEF archives.

```powershell
pwsh ./eng/pinvoke/verify-inputs.ps1 -ArchiveRoot artifacts/official-inputs
pwsh ./eng/pinvoke/export-official.ps1
pwsh ./eng/pinvoke/verify-official-contracts.ps1
pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke -NuGetSource "$PWD/artifacts/official-inputs"
pwsh ./eng/pinvoke/run-official.ps1 -Mode Measure -NuGetSource "$PWD/artifacts/official-inputs"
```

### Inspect Common assemblies

Use the CI SDK and runtime for [Common inspection](runtime-binding.md#facade-binding) on each matching host.

```powershell
pwsh ./eng/pinvoke/export-official.ps1 -CommonOnly -TargetRid $rid
dotnet run --project tools/ContractExtractor -c Release -r $rid -- --common $rid artifacts/common-assets (git rev-parse HEAD) "artifacts/common-$rid.json"
```

Extraction writes package-qualified paths to `artifacts/official-assets/assets.json`. The contract check builds the extractor, regenerates metadata and inventory twice, and verifies both against the [committed profile](../contracts/158.0.70/). See [desktop fixtures](../tests/Switch/README.md#official-baselines) for isolated repeat runs, plugin checks and performance evidence.

`export-official.ps1 -CommonOnly` writes only the two managed implementations.

### Compare reports

Enable only `officialOnly` in CI to collect `common-<rid>` and `official-win-x64` artifacts. To compare downloaded reports, extract each Common artifact into its own named folder and run `& $python -B tests/Contracts/check_common.py (git rev-parse HEAD) common-win-x64/common.json common-win-x86/common.json common-win-arm64/common.json common-linux-x64/common.json common-linux-arm64/common.json common-osx-arm64/common.json`. Missing, duplicate or mixed-commit reports fail the comparison.
