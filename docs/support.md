# Verified CefSharp API scope

The verification profile pairs CefSharp 156.0.300 with the CEF distribution and API hashes in the [version lock](../eng/pinvoke/versions.lock.json). The Windows comparison uses the official WPF facade on x64 with net462. Portable OffScreen is exercised on Linux x64 and macOS arm64 with .NET 8, including a separately published signed macOS app.

## Preview packages

The `156.0.300-preview.5` local feed uses the `CefSharp.PInvoke.` prefix. The former `Team.` prefix appears in earlier evidence. Use matching versions across all direct references. The [Packaging suite](build-and-test.md#pack) checks consumption separately from source-based integration.

| TFM and RID | Package suffix | Deployment |
| --- | --- | --- |
| net462 / win-x64 | Wpf, WinForms or OffScreen | Common and Runtime are transitive. The helper uses .NET 8 x64. |
| net8.0 / linux-x64 | OffScreen.Portable.linux-x64 | Framework-dependent or self-contained, with or without single-file publishing. Keep the separate helper and adjacent CEF resources. |
| net8.0 / osx-arm64 | OffScreen.Portable.osx-arm64 | Framework-dependent or self-contained, with or without single-file publishing. Deploy the complete signed `.app`. |

The [native package checks](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49003955269) at `4bda1b1` passed all 11 deployments on Windows x64, Ubuntu 24.04 x64 and macOS arm64. Each `packaging-<rid>` artifact contains deployment, failure and dependency conflict reports. OffScreen rejected missing libraries and helpers, invalid ICU data, a mismatched CEF API hash and an incompatible renderer handshake. macOS also detected a modified signed resource.

Windows and Linux used the unsandboxed test configuration. macOS used ad hoc signing and a [mock Keychain for automated checks](macos-offscreen.md#verification). Production sandboxing, distribution signing and real Keychain access across upgrades still require verification.

### Dependency compatibility

Windows class libraries may consume the Common contract without specifying a RID. The executable must select win-x64. Use one CEF provider per application. The Windows Common and control references can coexist at the same version. A third-party package that still brings in official CefSharp, legacy Team packages or a second CEF distribution requires a compatible build of that dependency. Replace its upstream reference with the matching entry or split its browser-independent code into a separate package. Rebuild and restore the application after updating the dependency.

The transitive build targets use .NET 8 to check the selected TFM and RID in `project.assets.json`. `CSPINVOKE001` identifies the dependency chain and competing files during build or publish. `CSPINVOKE002` indicates an unreadable or inconsistent restore graph. Restore for the declared RID before retrying. Custom scripts that copy extra files outside the NuGet graph require a separate deployment review.

## Windows package switching

The [Switch suite](../tests/Switch/README.md) exercises CefSharp 156.0.300 and `156.0.300-preview.5` on Windows x64 with net462 and CEF 156.0.30 (API 999999). All three consumers are rebuilt for the official, replacement and restored stages. Each loads the unchanged frozen plugin and invokes its `IWebBrowser` initialization check. The helper requires .NET 8 x64.

| Host | Direct packages replaced | Verified behavior |
| --- | --- | --- |
| WPF | Common and Wpf | XAML/BAML lookup, CPU paint, PNG and custom CEF subdirectory |
| WinForms | WinForms | Child HWND parenting and resize, request handler and PNG |
| OffScreen | OffScreen, centrally versioned | CPU Bitmap, request handler and PNG |

All three check local navigation, JavaScript values and errors, browser disposal and helper exit. These results apply to the frozen samples. Consumer binaries without recompilation and in-place DLL replacement remain outside this scope. The [GUI checks](../tests/Gui/README.md) distinguish automatic input and geometry comparisons from physical desktop review. Windows [desktop sign-off](../tests/Gui/README.md#review-evidence) covers IME candidate placement, compositor and GPU behavior on both backends at 100% and 150% scaling. Run the frozen package switch at 100% scaling. The official WinForms sample failed its fixed 320×240 PNG check at 150% on Windows 10. The separate GUI fixture uses a 360×270 WinForms view at 150% to keep the color boundary on an integer CSS pixel. On macOS the [drag probe](../tests/Gui/README.md#automated-macos-drag) verifies AppKit and renderer responsiveness during system-driven or manual title-bar movement. The probe window is a test fixture only.

## Shared OffScreen scenario

[SharedOffScreen](../tests/Integration/SharedOffScreen) builds the same C# source against the official OffScreen type on Windows x64 (net462) and the portable type on Linux x64 and macOS arm64 (net8.0). Hosts initialize CEF, supply the browser and wait for navigation. The scenario calls the common script and Promise methods, checks an exception and a second document, and captures a 320×240 PNG and a 64×40 clip at scale 1. The portable clip must fit within the view. Windows controls, HWNDs, XAML, System.Drawing Bitmap and desktop input are outside this shared API.

WindowsControls runs the official and replacement hosts separately. The portable integration runners use the same loopback page. After clean shutdown each runner saves `shared-offscreen.json` with the scenario and page hashes. Compare the four reports with `python -B eng/pinvoke/shared_offscreen.py compare <directory>`. The [allowed differences](../tests/Integration/SharedOffScreen/platform-differences.json) cover the runner, backend and PNG encoding. Script results, decoded colors, geometry and exit status must match.

The [native verification run](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48944665249) passed the three Windows package round trips, both Windows control backends, the four-way OffScreen comparison and the signed macOS app. Use the automated drag result in the manual or scheduled workflow's `host-verification.json` to check desktop movement separately.

## API comparisons

The [verified member list](../contracts/156.0.300/verified-members.json) associates each Windows member with a comparison in `contracts.json` and each portable entry point with a fixture artifact. `Contracts` validates member identities by assembly asset and metadata token and writes `api-coverage.json` alongside the production Runtime binding report. `WindowsControls` compares behavior in separate official and replacement processes and writes the evidence from the desktop session.

| Behavior | Windows WPF | Portable OffScreen |
| --- | --- | --- |
| Keyboard and IME | WPF text cursor on editor hover, both `SendKeyEvent` overloads, set, commit, cancel and finish composition, and character bounds on a focused editor | No desktop input surface |
| Script and binding | Scalar and nested results, async Promise and object invocation, callbacks and their lifetimes | The portable script methods use the same renderer protocol. Navigation, timeout and origin checks run in the portable fixture. |
| Requests | Request context identity, cookie isolation, interception and asynchronous resource reads | Shared request-context and network fixtures use the portable browser. Scoped browser callbacks receive a null control. |
| Downloads | Handler approval and denial, direct start, deferred save, pause, resume and cancel | `StartDownloadAsync` submits the request and the handler reports its outcome. Portable tests use an explicit path and check cancellation and deferred callback release on close. |
| DevTools | Typed client, raw messages, JSON and dictionary arguments, errors, events and PNG capture | `ExecuteDevToolsMethodAsync` returns response JSON, and protocol errors fault the Task. `DevToolsEvent` is raised on the CEF UI thread. Tests exercise concurrent commands, event isolation, timeout and close. |

Synchronous WCF binding, the native DevTools window, further generated DevTools domain members, and platform dialog behavior remain pending. The full inventory records API classification separately from the verified scope above.
