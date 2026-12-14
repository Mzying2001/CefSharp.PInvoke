# Verified CefSharp API scope

## Runtime verification

The signed net8.0 Runtime targets win-x64, linux-x64 and osx-arm64. Contracts checks the managed Common facade and the replacement surface on each RID. Windows desktop hosts target net8.0-windows and use the original CefSharp 158.0.70 .NETCore assemblies. The portable tests use the independent OffScreen implementation.

### Dependency compatibility

The independent core packages contain Backend.Cef and Backend.Cef.Interop without a CefSharp dependency. The Runtime references the CefSharp interface assembly and backend. Only the desktop hosts load WindowsDesktop.

## Windows package switching

Direct [Windows comparisons](runtime-binding.md#acceptance) verify the application DLL, compiled WPF BAML, the WinForms child HWND and OffScreen rendering. The [package checks](build-and-test.md#pack) cover Debug and framework-dependent multi-file Release on win-x64. The [frozen hosts](../tests/Switch/README.md) verify switching back to the same official version after rebuilding the application with unchanged source and plugin bytes.

## Shared OffScreen scenario

[SharedOffScreen](../tests/Integration/SharedOffScreen) builds one .NET 8 business assembly. Windows runs it with the original desktop control against each Runtime and with the source-built console control against the replacement Runtime. Linux x64 and macOS arm64 use the same business DLL and console API. Each process loads the loopback page, evaluates scripts and a Promise, checks an exception and a second document, and captures a 320×240 PNG and a 64×40 clip.

Compare the five `shared-offscreen.json` reports with `python -B eng/pinvoke/shared_offscreen.py compare <directory>`. The checks require matching business DLL and page hashes, the expected control and Runtime in each process, identical script results, decoded colors, geometry and clean shutdown. The [allowed differences](../tests/Integration/SharedOffScreen/platform-differences.json) cover platform details and PNG encoding.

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
