# Runtime binding

Windows x64, x86 and ARM64 compare the replacement Runtime with CefSharp 158.0.70 .NETCore on .NET 8. The [archived desktop observations](../tests/Switch/evidence/win-x64/acceptance.json) and [reference metadata](build-and-test-details.md#official-baselines-and-contracts) use Windows x64.

## Runtime build

The [input lock](../eng/pinvoke/versions.lock.json) fixes upstream source, signing key and package hashes. The official Runtime reference supplies the identity `CefSharp.Core.Runtime, Version=158.0.70.0, Culture=neutral, PublicKeyToken=40c4b6fc221f4138`. Independent PInvoke revisions change the file and product versions while preserving this binding identity and `Cef.CefSharpVersion`. See [version rules](../.agents/skills/update-pinvoke-version/SKILL.md). Verify the implementation by file hash because the replacement shares that identity. Keep the official mixed Runtime, Ijwhost and BrowserSubprocess in the Windows comparison deployment.

## Facade binding

The [API inventory](../contracts/158.0.70/api-inventory.json) uses Common references from `ref/net6.0` and control references from `ref/net6.0-windows7.0`. The [metadata](../contracts/158.0.70/assembly-refs.json) distinguishes reference assemblies, implementation callers and official-only files. The five callers come from Common’s `runtimes/win-x64/lib/net6.0` and the three controls’ `lib/net6.0-windows7.0`. Static references do not establish dispatch through the replacement Runtime.

Run the Contracts suite on the target RID. It runs a signed test substitute, a missing-Runtime negative control and the production implementation in separate directories and processes. The substitute verifies getter and request context handler dispatch. The production probe loads the Core types, checks seven derived wrappers and their disposal hooks, and repeats the getter in a console process with only Microsoft.NETCore.App. Windows also constructs settings for all three controls and isolates the WinForms designer dependency. Keep Microsoft.DotNet.DesignTools.Server out of application output.

The [Runtime surface](../contracts/158.0.70/CefSharp.Core.Runtime.txt) must match on each RID. The extractor compares the official and replacement metadata for 15 visible types, including inheritance, implemented interfaces, method slots, visibility, parameter defaults, property accessors and the protected disposal field. The production probe binds a consumer compiled against the official Runtime and checks derived disposal dispatch. It also checks the byte layout and JSON properties of `Rect` and the JSON round trip of `UrlRequestFlags`.

[Unresolved references](../contracts/158.0.70/runtime-gaps.json) identify the caller, token, signature, affected RIDs and feature. The probe rejects new or stale gaps. The reports under `artifacts/runtime/<rid>/contracts/<run>/` record the assemblies actually loaded, hashes, resolutions and coverage. The separate OffScreen host probe initializes a real browser through the production Runtime on each RID and verifies the evidence listed in `verified-members.json`.

Contracts also compares the signed .NET 8 OffScreen control with the Windows implementation. The comparison includes assembly identity, implemented interfaces, constructors, events, methods, property accessors and public fields. Only the desktop bitmap helpers and their popup blending enum are excluded. The control report in `control/api.json` records both file hashes.

The shared OffScreen scenario is compiled once against the .NET 8 control. CI passes the same `SharedOffScreen.dll` to the two Windows desktop processes and three console hosts. Each process records the SHA256 of the business assembly, control and Runtime in `images.json`.

The Runtime and the standalone browser fixtures share one browser session per process. Each browser has its own native client and callbacks. Closing a browser cancels its pending scripts while scripts in other browsers can still complete. Shutdown drains the CEF UI queue after the last close callback and releases the request contexts on the initialization thread.

Windows and Linux default to the multithreaded CEF message loop. If you choose a single-threaded native loop, call `Cef.RunMessageLoop()` on the initialization thread. Close browsers and finish pending work before calling `Cef.QuitMessageLoop()`, then call `Cef.Shutdown()` on the initialization thread after the loop returns. For a manually driven external pump, provide a browser process handler and call `Cef.DoMessageLoopWork()` regularly on that thread, including when no scheduling request arrives. The [macOS console loop](#windowless-console-host) uses AppKit for scheduling.

Register custom schemes before initialization with `CefSettingsBase.RegisterScheme`. A supplied `IApp` controls native scheme registration through its temporary registrar. Accepted schemes and flags propagate to child processes. Settings factories are installed on the global request context before the context notification. Runtime factory registration selects handlers for existing schemes.

The Linux helper path defaults to `Backend.Subprocess` beside the application. macOS uses an external message pump on the AppKit main thread and resolves the framework and role helpers inside the app bundle. Only Windows accepts child windows.

Register JavaScript objects with `Register(name, value, options)`. Calls are asynchronous. Browser and document lifetime determine when the renderer can still invoke a callback. The Windows controls fixture compares returned values, rejected promises and navigation behavior in separate processes.

### Windowless console host

A `net8.0` class library references `CefSharp.PInvoke.OffScreen`. A console application specifies its RID before restore and references both `CefSharp.PInvoke.OffScreen` and `CefSharp.PInvoke.Native.<rid>` at the same exact version. Linux deploys files beside the executable. macOS deploys an application bundle.

The browser checks the default renderer helper and the locked ICU data before CEF initialization. A missing helper or corrupt `icudtl.dat` reports the RID and path. Restore the matching package payload if the reported SHA256 differs.

Set `WindowlessRenderingEnabled = true` on `CefSharp.OffScreen.CefSettings`. For explicit shutdown, set `CefSharpSettings.ShutdownOnExit = false`. Configure the message loop before initialization.

| Platform | `MultiThreadedMessageLoop` | `ExternalMessagePump` | Console main thread |
| --- | --- | --- | --- |
| Windows and Linux | `true` | `false` | Wait for the worker while CEF runs its own UI thread. |
| macOS | `false` | `true` | Call `Cef.RunMessageLoop()` so AppKit can process events and CEF work. |

1. Call `Cef.Initialize` once on the main thread. The [console fixture](../tests/Integration/OffScreenHost/ConsoleApplication.cs) passes an `IApp` to receive process callbacks. If initialization returns false, return `(int)Cef.GetExitCode()` on the same thread without starting browser work.
2. Signal the worker from `IBrowserProcessHandler.OnContextInitialized`. Dispose its browsers before the worker finishes. On macOS, schedule `Cef.QuitMessageLoop` through `Cef.UIThreadTaskFactory` in the worker’s `finally` block. AppKit handles scheduling during the loop, so the application only observes schedule callbacks.
3. After the worker finishes and any main-thread loop returns, call `Cef.Shutdown()` on the initialization thread in a `finally` block. Propagate worker exceptions after cleanup.

When migrating from the previous console helper, move initialization and shutdown into the application entry point and recompile.

### Custom managed subprocesses

Call `new CefSharp.BrowserSubprocess.BrowserSubprocessExecutable().Main(args, handler)` from the child entry point to receive [renderer callbacks](support.md#managed-renderer-callbacks). Reference the matching `CefSharp.BrowserSubprocess.Core.dll` explicitly or load it at runtime as in the [desktop probe](../tests/Gui/WindowsControls/Renderer.cs). The Windows Native package deploys this assembly. On Linux and macOS it comes from the Runtime package for the selected RID. Default native sandbox helpers do not load managed handlers.

### Command-line switches

When a switch already exists on the command line, the runtime preserves it over an entry in `CefCommandLineArgs`. For `enable-features` and `disable-features`, `CefSharpSettings.MergeFeaturesCommandLineArgs` selects whether to merge CEF's feature list with the configured value or replace it. Preserve CEF's defaults when hosting Chrome child windows.

### Relaunching a Windows application

CEF allows one browser process per `RootCachePath`. When a second process notifies the first, `Cef.Initialize` returns `false` and `Cef.GetExitCode()` returns `ResultCode.NormalExitProcessNotified` (24). The same early exit completes `Cef.InitializeAsync` with `false`. Exit without creating a browser or calling `Cef.Shutdown`. Check other exit codes separately.

Pass an `IBrowserProcessHandler` to `Cef.Initialize` to handle the notification in the first process. CEF calls `OnAlreadyRunningAppRelaunch` on its UI thread with read-only command-line arguments and the working directory. Post window operations to the application UI thread and return `true` to handle the launch. Returning `false` or omitting the handler lets CEF open a default Chromium window.

## Windows packages

Target `net8.0-windows` and select a single RID before restore. Match `PlatformTarget` to the RID (`win-x86` → `x86`, `win-x64` → `x64`, `win-arm64` → `ARM64`). Restore again when changing architectures. This WPF example takes the package version from the consuming project.

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-arm64</RuntimeIdentifier>
  <PlatformTarget>ARM64</PlatformTarget>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="CefSharp.PInvoke.Wpf" Version="[$(CefSharpPInvokePackageVersion)]" />
  <PackageReference Include="CefSharp.PInvoke.Native.$(RuntimeIdentifier)" Version="[$(CefSharpPInvokePackageVersion)]" />
</ItemGroup>
```

Use the version in [the generated package manifest](build-and-test-details.md#package-verification). Each desktop entry brings in Common. The application must also reference `CefSharp.PInvoke.Native.$(RuntimeIdentifier)` at the same version. Libraries can remain RID-free. Common supplies the original CefSharp and Core assemblies, depends on the signed Runtime and checks for competing package providers at build and publish time. Multiple controls can share one version.

Debug starts the .NET 8 apphost with `subprocess/Backend.Subprocess.exe`. Other configurations use the CEF sandbox launcher as `App.exe` with the native `App.dll`. The bootstrap loads `managed/App.dll` through hostfxr. Its dependency manifest, runtime configuration and managed dependencies stay in `managed/`. Build and publish place application content and plugins relative to the executable, with no extra copy in `managed/`. Keep the executable, DLLs, `App.exe.cef` and `subprocess/` together. Launch the executable after a framework-dependent multi-file publish. Single-file, self-contained, trimmed and Native AOT deployment are unsupported.

Build and publish apply the managed entry assembly's Windows version information to a private copy of the GUI or console launcher. Set `AssemblyTitle` for the file description shown in Task Manager, `Product` for the product name, and `FileVersion` and `InformationalVersion` for version strings. Set `ApplicationIcon` to an ICO file to replace the default launcher icon. Window titles remain under application control. Rebuild after changing application metadata before using `publish --no-build`. Sign the final EXE after publishing.

## Acceptance

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite WindowsControls` in a logged-in Windows desktop session with the pinned .NET 8 Desktop runtime and Windows CEF build dependencies. The fixture uses original WPF, WinForms and OffScreen DLLs with the signed replacement Runtime. It checks two WPF controls, CPU Bitmap capture, DevTools PNG capture and a real child HWND. For HWND hosting, the CEF UI thread signals `DoClose`, the owner STA destroys the parent window, and the CEF UI thread reports `OnBeforeClose` before final Shutdown. The fixture records assembly identity, helper processes and thread IDs under `artifacts/<rid>/controls/`.

The shared OffScreen comparison checks WPF and WinForms object contracts and records each host's spelling outcome in `shared-offscreen.json`. If either browser leaves the word unmarked, `ReplaceMisspelling` receives partial coverage. A marked word must be replaced exactly. Check `runtime.log` for the focus state, language preferences, spelling flag, marked word and elapsed time of each attempt.

The Windows fixture also compares request context identity and cookie storage against the official Runtime in a separate process. Set a WPF control's `RequestContext` before browser creation. The fixture checks independent and shared storage, HttpOnly URL visits, flush and deletion, and compares the Cookie headers received by the loopback server.

The network fixture exercises `RequestHandler` and resource callbacks on CEF IO. Its differential report includes redirect handling, delayed continuation, cancellation, failed connections and response filtering. For OffScreen, set `automaticallyCreateBrowser: false`, assign handlers before `CreateBrowser()` and use `WaitForInitialLoadAsync()` for the first load. A request handler receives the initiating control and browser. Wait for `CanExecuteJavascriptInMainFrame` before evaluating a script.

Requests selected by a browser handler, request context handler or scheme factory can supply an `IResourceHandler`. The fixture verifies known and unknown lengths, legacy reads, a paused asynchronous read, read failure, cancellation on page navigation and cancellation on browser close. The runtime stages deferred writes in managed memory and transfers the completed chunk on CEF IO. The fixture checks that continuing after cancellation leaves the request closed. Range requests exercise asynchronous skips. The browser request handler takes precedence over the control factory, followed by the context handler and the scheme factory.

Use the CEF UI thread for preference access and observer registration. Dispose the returned registration to stop notifications. A null value fails the type check for a string preference. Save and restore the original value when making a temporary change. Website and content settings use the requesting and top-level URLs. `ResolveHostAsync` returns CEF’s status and resolved addresses.

URL request probes compare file and byte uploads, progress, response state and HTTP authentication. The TLS fixture accepts or cancels a specific temporary loopback certificate and declines client authentication. It does not install a trust root. Selection of a personal client certificate remains unverified.

The WPF download comparison exercises `DownloadHandler` and `IBrowserHost.StartDownload` against the same loopback attachments. It checks approval and denial of a link click, deferred continuation, pause and resume, cancellation, file bytes and callback delivery on the CEF UI thread. The native download path can display a Save As dialog. The fixture uses an explicit destination and disables the dialog.

The official DevTools facade supports raw messages, JSON and dictionary arguments, command responses and event subscriptions through the replacement Runtime. The fixture checks `Page.enable`, load events, `Runtime.evaluate`, `Runtime.callFunctionOn`, PNG capture and script evaluation after navigating a second browser with DevTools attached. A DevTools command pending when the replacement browser closes completes with a protocol error. See the [verified API scope](support.md).

The [official fixtures](../tests/Switch/README.md#official-baselines) verify navigation, scripts, rendering, the frozen plugin and clean exit. The [behavior profile](../contracts/158.0.70/behavior.json) identifies the corresponding observations. WindowsControls runs each frozen executable and application DLL against both implementations, reusing the compiled WPF BAML. The comparison checks events, settings, loaded modules, script results, screenshots, the renderer executable and process cleanup. See `hosts/<run>/<control>/comparison/` within the controls report.
