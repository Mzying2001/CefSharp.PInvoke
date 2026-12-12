# Runtime binding

The validation target is CefSharp 156.0.300 on WPF, .NET Framework 4.6.2 and Windows x64. The locked official packages supply the interface assembly and the reference identity for the replacement Runtime.

## Runtime build

On Windows with the .NET 8 SDK and .NET Framework 4.6.2 Developer Pack, run `pwsh ./eng/pinvoke/build.ps1 -Rid win-x64 -Configuration Release`. The script extracts the locked inputs, builds `CefSharp.Core.Runtime.dll` from the [Runtime adapter](../src/CefSharp.Runtime/CefSharp.Runtime.csproj), compares its assembly name and full public key with the x64 official Runtime, and verifies the resulting strong-name signature using `sn.exe -vf`. The upstream signing key is fetched from the locked commit and verified against its SHA256.

The Windows x64 build passed with identity `CefSharp.Core.Runtime, Version=156.0.300.0, Culture=neutral, PublicKeyToken=40c4b6fc221f4138`.

The net462 adapter resolves the default helper relative to its own assembly. It reports the version and API constants checked by the native loader. When the application enables close tracking before initialization, the adapter increments the official browser counter on creation and decrements it after the final close callback. Native loading-state notifications drive the facade's navigation tasks independently of main-frame load events. WinForms resize requests update the child HWND on the CEF UI thread.

## Facade binding

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Contracts`. The verifier compiles the probe against the official assemblies and runs the same EXE in separate Windows x64 processes with the signed test Runtime and with the Runtime absent. The official `Cef.CefSharpVersion` returned the test marker. The official `RequestContext(IRequestContextHandler)` constructor forwarded the supplied handler to the test Runtime, which invoked it once with the marker and checked the by-reference return value. The process with the Runtime absent produced a `FileNotFoundException` at the getter.

The [binding report](../tests/Contracts/evidence/win-x64/runtime-binding.json) records process exit codes, loaded assembly identities and SHA256 hashes, and CLR resolution of the TypeRef, MemberRef, TypeSpec and MethodSpec records that reference Runtime. Four of 295 references resolved against the test Runtime. The 291 unresolved entries identify the missing types and methods by token and signature. Calls that require these references can fail during type loading or JIT compilation. Areas covered by those entries include initialization and shutdown, browser adapters, settings, cookie and request contexts, and native wrappers.

## WPF package draft

Run `pwsh ./eng/pinvoke/pack.ps1 -Rid win-x64 -Configuration Release` to create a local feed under `artifacts/runtime/win-x64/pack/`. `Team.CefSharp.PInvoke.Wpf` carries the three locked official managed DLLs and their license. It depends on the matching `Team.CefSharp.PInvoke.Runtime` draft, which supplies the signed adapter and its signed Windows .NET Framework backend assemblies under `runtimes/win-x64/lib/net462/`. The browser fixture stages the locked CEF distribution beside the consumer and beside the .NET 8 apphost in the `subprocess` directory.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Packaging` to restore a consumer through the WPF entry package into a fresh NuGet package cache and publish it to an isolated directory. The [publish report](../tests/Packaging/evidence/win-x64/package-publish.json) records the `156.0.300-preview.2` package payloads, selected RID asset, file hashes and actual loaded Runtime. The published consumer returned the official baseline value `156.0.300.0`. The verifier checked all three official DLL hashes and compared the selected Runtime with the production adapter build.

## Acceptance

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite WindowsControls` in a logged-in Windows desktop session with the .NET Framework 4.6.2 Developer Pack and the Windows CEF build dependencies. The fixture uses original WPF and OffScreen DLLs with the signed replacement Runtime. It checks two WPF controls, CPU Bitmap capture, DevTools PNG capture and a real child HWND. For HWND hosting, the CEF UI thread signals `DoClose`, the owner STA destroys the parent window, and the CEF UI thread reports `OnBeforeClose` before final Shutdown. The fixture records assembly identity, helper processes and thread IDs under `artifacts/win-x64/controls/`.

The Windows fixture also compares request context identity and cookie storage against the official Runtime in a separate process. Set a WPF control's `RequestContext` before browser creation. The fixture checks independent and shared storage, HttpOnly URL visits, flush and deletion, and compares the Cookie headers received by the loopback server.

The network fixture exercises `RequestHandler` and resource callbacks on CEF IO. Its differential report includes redirect handling, delayed continuation, cancellation, failed connections and response filtering. Portable OffScreen exposes the same request handler and resource request handler factory for registration before the first `LoadAsync` call. Portable callbacks receive scoped browser and frame arguments where CEF supplies them, and a null `IWebBrowser` control.

Requests selected by a browser handler, request context handler or scheme factory can supply an `IResourceHandler`. The fixture verifies known and unknown lengths, legacy reads, a paused asynchronous read, read failure, cancellation on page navigation and cancellation on browser close. The runtime stages deferred writes in managed memory and transfers the completed chunk on CEF IO. The fixture checks that continuing after cancellation leaves the request closed. Request context preferences, website and content settings, host resolution and request post data remain pending.

The WPF download comparison exercises `DownloadHandler` and `IBrowserHost.StartDownload` against the same loopback attachments. It checks approval and denial of a link click, deferred continuation, pause and resume, cancellation, file bytes and callback delivery on the CEF UI thread. The native download path can display a Save As dialog. The fixture uses an explicit destination and disables the dialog.

The official DevTools facade supports raw messages, JSON and dictionary arguments, command responses and event subscriptions through the replacement Runtime. The fixture checks `Page.enable`, load events, `Runtime.evaluate`, `Runtime.callFunctionOn`, PNG capture and script evaluation after navigating a second browser with DevTools attached. A DevTools command pending when the replacement browser closes completes with a protocol error. See the [verified API scope](support.md).

The version getter and request context handler callback both reached the test Runtime through the original official facade. The production draft passed restore, publish and getter execution. The frozen WPF fixture passed an independent smoke run with the official backend, including navigation, JavaScript, screenshot, plugin loading and shutdown. See the [acceptance record](../tests/Contracts/evidence/win-x64/acceptance.json).

The unchanged probe EXE establishes binary binding for the two tested calls. Full application package switching, old plugin compatibility with the replacement backend and deployment without recompilation still require verification.
