# Verified CefSharp API scope

## Runtime verification

The signed net8.0 Runtime targets win-x64, linux-x64 and osx-arm64. Contracts checks the managed Common facade and the replacement surface on each RID. Windows desktop hosts target net8.0-windows and use the original CefSharp 158.0.70 .NETCore assemblies. The portable tests use the independent OffScreen implementation.

### Dependency compatibility

The independent core packages contain Backend.Cef and Backend.Cef.Interop without a CefSharp dependency. The Runtime references the CefSharp interface assembly and backend. Only the desktop hosts load WindowsDesktop.

## Windows package switching

Direct [Windows comparisons](runtime-binding.md#acceptance) verify the application DLL, compiled WPF BAML, the WinForms child HWND and OffScreen rendering. The [package checks](build-and-test.md#pack) cover Debug and framework-dependent multi-file Release on win-x64. The [frozen hosts](../tests/Switch/README.md) verify switching back to the same official version after rebuilding the application with unchanged source and plugin bytes.

## Shared OffScreen scenario

[SharedOffScreen](../tests/Integration/SharedOffScreen) builds the same C# source against the official OffScreen type on Windows x64 (net8.0-windows) and the portable type on Linux x64 and macOS arm64 (net8.0). Hosts initialize CEF, supply the browser and wait for navigation. The scenario calls the common script and Promise methods, checks an exception and a second document, and captures a 320×240 PNG and a 64×40 clip at scale 1. The portable clip must fit within the view. Windows controls, HWNDs, XAML, System.Drawing Bitmap and desktop input are outside this shared API.

WindowsControls runs the official and replacement hosts separately. The portable integration runners use the same loopback page. After clean shutdown each runner saves `shared-offscreen.json` with the scenario and page hashes. Compare the four reports with `python -B eng/pinvoke/shared_offscreen.py compare <directory>`. The [allowed differences](../tests/Integration/SharedOffScreen/platform-differences.json) cover the runner, backend and PNG encoding. Script results, decoded colors, geometry and exit status must match.

## API comparisons

The [verified member list](../contracts/158.0.70/verified-members.json) associates each Windows member with a comparison in `contracts.json`. `Contracts` validates member identities by assembly asset and metadata token and writes `api-coverage.json` alongside the production Runtime binding report. `WindowsControls` compares behavior in separate official and replacement processes and writes the evidence from the desktop session.

| Behavior | Windows WPF | Portable OffScreen |
| --- | --- | --- |
| Process relaunch | Synchronous and asynchronous early exit, `Cef.GetExitCode()`, context initialization and relaunch callbacks on the CEF UI thread | No browser process handler API |
| Keyboard and IME | WPF text cursor on editor hover, both `SendKeyEvent` overloads, set, commit, cancel and finish composition, and character bounds on a focused editor | No desktop input surface |
| Script and binding | Scalar and nested results, async Promise and object invocation, callbacks and their lifetimes | The portable script methods use the same renderer protocol. Navigation, timeout and origin checks run in the portable fixture. |
| Requests | Request context identity, cookie isolation, interception and asynchronous resource reads | Shared request-context and network fixtures use the portable browser. Scoped browser callbacks receive a null control. |
| Downloads | Handler approval and denial, direct start, deferred save, pause, resume and cancel | `StartDownloadAsync` submits the request and the handler reports its outcome. Portable tests use an explicit path and check cancellation and deferred callback release on close. |
| DevTools | Typed client, raw messages, JSON and dictionary arguments, errors, events and PNG capture | `ExecuteDevToolsMethodAsync` returns response JSON, and protocol errors fault the Task. `DevToolsEvent` is raised on the CEF UI thread. Tests exercise concurrent commands, event isolation, timeout and close. |

The native DevTools window, further generated DevTools domain members, and platform dialog behavior remain pending. The full inventory records API classification separately from the verified scope above.
