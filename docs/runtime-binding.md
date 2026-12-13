# Runtime binding

The official desktop baseline covers CefSharp 158.0.70 .NETCore on .NET 8 for Windows x64. See [reproduction commands](build-and-test.md#official-inputs-and-contracts) and [desktop observations](../tests/Switch/evidence/win-x64/acceptance.json).

## Runtime build

The [input lock](../eng/pinvoke/versions.lock.json) fixes upstream source, signing key and package hashes. The official Runtime reference supplies the identity `CefSharp.Core.Runtime, Version=158.0.70.0, Culture=neutral, PublicKeyToken=40c4b6fc221f4138`. Verify the implementation by file hash because the replacement shares that identity. Keep the official mixed Runtime, Ijwhost and BrowserSubprocess in the Windows comparison deployment.

## Facade binding

The [API inventory](../contracts/158.0.70/api-inventory.json) uses Common references from `ref/net6.0` and control references from `ref/net6.0-windows7.0`. The [metadata](../contracts/158.0.70/assembly-refs.json) distinguishes reference assemblies, implementation callers and official-only files. The five callers come from Common’s `runtimes/win-x64/lib/net6.0` and the three controls’ `lib/net6.0-windows7.0`. Static references do not establish dispatch through the replacement Runtime.

The Common probe checks the locked managed DLLs in isolation on each host. It records PE flags, assembly references, native imports, module initializers and types that require Runtime. Windows x64 and Linux x64 loaded all 346 CefSharp types and 1,206 CefSharp.Core types. Seven derived types need Runtime for further checks. Revisit `CefLibraryHandle` imports from kernel32.dll and the Core module initializer’s Windows library and helper path selection during browser tests. Non-Windows browser operation remains unverified.

### Relaunching a Windows application

CEF allows one browser process per `RootCachePath`. When a second process notifies the first, `Cef.Initialize` returns `false` and `Cef.GetExitCode()` returns `ResultCode.NormalExitProcessNotified` (24). The same early exit completes `Cef.InitializeAsync` with `false`. Exit without creating a browser or calling `Cef.Shutdown`. Check other exit codes separately.

Pass an `IBrowserProcessHandler` to `Cef.Initialize` to handle the notification in the first process. CEF calls `OnAlreadyRunningAppRelaunch` on its UI thread with read-only command-line arguments and the working directory. Post window operations to the application UI thread and return `true` to handle the launch. Returning `false` or omitting the handler lets CEF open a default Chromium window.

## Windows packages

[Packing the Windows compatibility packages](build-and-test.md#pack) creates a local feed under `artifacts/runtime/win-x64/pack/`. The Windows x64 preview targets net462. Replace each direct `CefSharp.Common`, `CefSharp.Wpf`, `CefSharp.WinForms` or `CefSharp.OffScreen` reference with the matching `CefSharp.PInvoke.*` package at the same preview version. A control package references Common transitively, which supplies the original interface and facade assemblies and depends on the signed replacement Runtime.

The Runtime package deploys its net462 assemblies to the application's existing `CefSharpTargetDir` (the executable directory by default). The `subprocess` directory underneath contains the helper, its separate .NET 8 assemblies and the shared CEF installation. The Debug helper requires the Windows x64 .NET 8 runtime. Release uses the CEF bootstrap for the browser and native child processes. Keep the executable, adjacent client DLL, managed executable, configuration and deployment sidecar together. For a custom subdirectory the existing application configuration must allow the CLR to probe that directory.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Packaging` to check the package payloads, restore each control entry in its own NuGet cache, publish and verify the actual loaded assemblies. The subprocess directory includes the CefSharp and CEF licenses and CEF credits. The [archived publish report](../tests/Packaging/evidence/win-x64/package-publish.json) covers the earlier WPF draft.

## Acceptance

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite WindowsControls` in a logged-in Windows desktop session with the .NET Framework 4.6.2 Developer Pack and the Windows CEF build dependencies. The fixture uses original WPF and OffScreen DLLs with the signed replacement Runtime. It checks two WPF controls, CPU Bitmap capture, DevTools PNG capture and a real child HWND. For HWND hosting, the CEF UI thread signals `DoClose`, the owner STA destroys the parent window, and the CEF UI thread reports `OnBeforeClose` before final Shutdown. The fixture records assembly identity, helper processes and thread IDs under `artifacts/win-x64/controls/`.

The Windows fixture also compares request context identity and cookie storage against the official Runtime in a separate process. Set a WPF control's `RequestContext` before browser creation. The fixture checks independent and shared storage, HttpOnly URL visits, flush and deletion, and compares the Cookie headers received by the loopback server.

The network fixture exercises `RequestHandler` and resource callbacks on CEF IO. Its differential report includes redirect handling, delayed continuation, cancellation, failed connections and response filtering. Portable OffScreen exposes the same request handler and resource request handler factory for registration before the first `LoadAsync` call. Portable callbacks receive scoped browser and frame arguments where CEF supplies them, and a null `IWebBrowser` control.

Requests selected by a browser handler, request context handler or scheme factory can supply an `IResourceHandler`. The fixture verifies known and unknown lengths, legacy reads, a paused asynchronous read, read failure, cancellation on page navigation and cancellation on browser close. The runtime stages deferred writes in managed memory and transfers the completed chunk on CEF IO. The fixture checks that continuing after cancellation leaves the request closed. Request context preferences, website and content settings, and host resolution remain pending.

The WPF download comparison exercises `DownloadHandler` and `IBrowserHost.StartDownload` against the same loopback attachments. It checks approval and denial of a link click, deferred continuation, pause and resume, cancellation, file bytes and callback delivery on the CEF UI thread. The native download path can display a Save As dialog. The fixture uses an explicit destination and disables the dialog.

The official DevTools facade supports raw messages, JSON and dictionary arguments, command responses and event subscriptions through the replacement Runtime. The fixture checks `Page.enable`, load events, `Runtime.evaluate`, `Runtime.callFunctionOn`, PNG capture and script evaluation after navigating a second browser with DevTools attached. A DevTools command pending when the replacement browser closes completes with a protocol error. See the [verified API scope](support.md).

The [official fixtures](../tests/Switch/README.md#official-baselines) verify navigation, scripts, rendering, the frozen plugin and clean exit. The [behavior profile](../contracts/158.0.70/behavior.json) identifies the corresponding observations. Replacement binding and package switching require their own evidence.
