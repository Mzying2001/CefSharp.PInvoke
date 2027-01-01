# Verified CefSharp API scope

## Runtime verification

The recorded coverage below applies to win-x64, linux-x64 and osx-arm64. The [six-RID candidate](offscreen-verification.md#recorded-verification-runs) also passed automated checks on win-x86, win-arm64 and linux-arm64. The figures below exclude those three targets. Contracts checks the managed Common facade and the replacement surface on each RID. Windows desktop hosts target net8.0-windows and use the original CefSharp 158.0.70 .NETCore assemblies. The [console host](runtime-binding.md#windowless-console-host) uses the .NET 8 OffScreen control built from the same release on all three platforms.

### Dependency compatibility

The independent core packages contain Backend.Cef and Backend.Cef.Interop without a CefSharp dependency. The Runtime references the CefSharp interface assembly and backend. Only the desktop hosts load WindowsDesktop.

## Windows package switching

Direct [Windows comparisons](runtime-binding.md#acceptance) verify the application DLL, compiled WPF BAML, the WinForms child HWND and OffScreen rendering. The [package checks](build-and-test-details.md#deployment-checks) cover Debug and framework-dependent multi-file Release on win-x64. The [frozen hosts](../tests/Switch/README.md) verify switching back to the same official version after rebuilding the application with unchanged source and plugin bytes.

## Shared OffScreen scenario

[SharedOffScreen](../tests/Integration/SharedOffScreen) builds one .NET 8 business assembly. Windows runs it with the original desktop control against each Runtime and with the source-built console control against the replacement Runtime. Linux x64 and macOS arm64 use the same business DLL and console API. Each process loads the loopback page, evaluates scripts and a Promise, checks an exception and a second document, and captures a 320×240 PNG and a 64×40 clip.

Compare the five `shared-offscreen.json` reports with `python -B eng/pinvoke/shared_offscreen.py compare <directory>`. The checks require matching business DLL and page hashes, the expected control and Runtime in each process, identical script results, decoded colors, geometry and clean shutdown. The [allowed differences](../tests/Integration/SharedOffScreen/platform-differences.json) cover platform details and PNG encoding.

The host probes compare process callbacks, popup ownership, close order, wrapper disposal, window configuration, DevTools, search and command handling. Closing a native browser and disposing its cached host wrapper are separate operations. Disposing the host does not close the browser. Keep the host alive while its control still needs it.

Window message and HWND checks use Win32 on Windows. Linux and macOS probe rejection without side effects. A platform exception alone does not establish equivalent behavior. Dictionary checks require a distinct persisted word per control. Disabled commands and a spelling check with no active misspelling do not prove their positive effects.

## Automated desktop verification

Automated acceptance includes Windows popup geometry and hit testing with pixel inputs scaled for 96 and 144 DPI and the macOS CoreGraphics drag test. Track [interactive desktop review](../tests/Gui/README.md#interactive-review) separately. Automated runs leave Windows visual sign-off and physical dragging on Apple Silicon pending. They do not produce a reviewer signature or establish physical input.

## Member-level evidence

The CI behavior report tracks 682 direct members of 102 interfaces separately from the 19,160 reference metadata entries. A member counts globally when all applicable hosts have passing assertions. The report keeps lifecycle checks for interfaces without direct members, including `IRegistration`. Existing scenario mappings remain pending until backed by individual assertions. See [API behavior evidence](build-and-test-details.md#api-behavior-evidence) for reproduction.

The 158.0.70 comparison at `aada017` verified **678 of 682 members** and **98 of 102 interfaces** across applicable hosts. Each row uses its own applicable denominator. The candidate `158.0.70-candidate.52748913538.1` passed all 24 jobs, including all three Windows control upgrades and rollbacks. The verification checked 1,057 evidence digests. [Source and candidate run](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52748913538).

| Host | Verified | Partial | Missing | Pending | Inapplicable | Coverage | Verified interfaces |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux-x64 .NET 8 OffScreen | 642 | 0 | 0 | 1 | 39 | 99.84% | 93/94 |
| osx-arm64 .NET 8 OffScreen | 642 | 0 | 0 | 0 | 40 | 100.00% | 94/94 |
| win-x64 .NET 8 OffScreen | 644 | 0 | 0 | 2 | 36 | 99.69% | 92/94 |
| win-x64 Desktop OffScreen | 644 | 0 | 0 | 2 | 36 | 99.69% | 92/94 |
| win-x64 WPF | 663 | 0 | 0 | 2 | 17 | 99.70% | 97/99 |
| win-x64 WinForms | 604 | 0 | 0 | 0 | 78 | 100.00% | 92/92 |

All 30 `IBrowserSettings` members passed, including paired observations of all 27 writable properties on each host. Coverage includes agreement on settings that have no visible effect in the tested configuration. All six hosts replaced a word marked by the native spell checker. All hosts observed a capture error when the test audio utility disconnected and received samples on a subsequent stream. Windows OffScreen used CPU rendering in CI. A separate Windows comparison observed BGRA textures with both runtimes on desktop OffScreen and WPF, and with the replacement on .NET 8 OffScreen. The CI totals exclude local observations. At the same commit, six Windows texture checks and one Linux print cancellation check brought the combined totals to 682 of 682 members and 102 of 102 interfaces. The missing column counts unconditional `NotSupportedException` bodies in the five primary implementations scanned by [Runtime findings](../tests/Contracts/runtime_findings.py). Both `IBrowserHost.SendKeyEvent` overloads produced page keyboard events and text on all six hosts. On Linux and macOS, `IWindowInfo.SetAsChild(IntPtr)` is inapplicable because it requires a Windows HWND. The explicit bounds overloads and `SetAsPopup` store window metadata on those platforms. Creating a native child or popup from that metadata still requires Windows.

Production consumers resolved 143/143 Runtime references on Windows and 141/141 on each other RID. The Runtime comparison found no unmatched declarations. Of 19,160 public entries, 1,545 link directly to a caller or implementation. The separate declaration report still lists 3,061 pending entries, including 2,083 methods. In that report, another 828 entries have proxy evidence only and 838 have serialization samples only. The eight static review candidates per RID cover two settings lifetime properties, the base wrapper constructor, four managed settings or snapshot disposal hooks and the macOS source visitor. The frame releases its own reference independently. The OffScreen fixture verifies that disposing the host wrapper twice leaves the browser valid and rejects subsequent host calls.

[Supplemental Windows checks](build-and-test-details.md#additional-windows-model-checks) link observations to all 3,061 initially pending declarations, including the Windows SelfHost child entry point and three WPF handlers exercised with a synthetic pen. All 838 sample types have additional serialization checks. Of the 828 proxy entries, 219 events received injected streams, and 179 of those events also reached typed subscribers during real browser activity. The 608 methods exercised against live browsers include 473 typed returns, 132 protocol rejections and shared decoding errors for `DOM.getContentQuads`, `DOMStorage.getDOMStorageItems` and `DOMSnapshot.captureSnapshot`. Browser.Crash still has only proxy evidence. The remaining 40 events lack direct browser-host delivery. Separate target fixtures verify 12 socket and three Bluetooth event types through live WebSocket forwarding. Windows page targets reject BluetoothEmulation and SmartCardEmulation commands with code `-32601`. Browser-level Bluetooth emulation enables the device chooser check. Bluetooth operation events still lack direct page delivery. The locked Chromium build enables the smart-card handler only on ChromeOS. The 40 events and one proxy method remain visible in the direct coverage totals. Their reviewed limitations do not block compatibility acceptance. These counts do not establish native delivery.

The combined declaration review passed for all 19,160 entries with no outstanding paired differences. Both runtimes throw `NullReferenceException` when reading `UrlRequest.RequestStatus` after `Dispose(true)`. The replacement checks the native lifetime before accessing the request.

Real WinForms and WPF popups report address and loading changes to their handlers. The parent control retains its own address. WinForms also verifies page focus and blur when focus moves between the browser and a sibling control, and checks parent window movement delivery, unsubscription and hook release.

The shared request checks cover header replacement, referrer policy, request classification, wrapper identity, post elements and disposal. After the first non-null `IRequest.PostData` read, assigning another body changes the submitted data but leaves the cached wrapper in place, even after that wrapper is disposed. The frame navigation fixture checks the submitted bytes against the loopback response.

All six hosts verified downloads, file selection, JavaScript dialogs, PDF generation, media requests and permission prompts. Linux required Xvfb for prompt delivery. Native `IBrowserHost.Print` cancellation passed on all four Windows hosts and macOS in CI. An Ubuntu check at the candidate commit confirmed cancellation through the XDG print portal. [Linux console browser](linux-offscreen.md#console-browser).

The link context menu test exercises all 49 menu model members through command and index operations. It verifies link parameters, cancellation, command delivery and callback disposal.

All controls check history transitions, both reload modes, cancelled loads, focused main frame identity, zoom and audio mute restoration. Forced close checks observe popup removal on desktop controls and browser invalidation in OffScreen. An isolated request context exercises cookie enumeration, HttpOnly filtering, flush, deletion and callback disposal after completion. The controls also check load handler replacement and restoration, HTTP status and cancellation events, document dimensions, navigation entries and windowless frame rate changes where applicable.

JavaScript can send strings and structured values through `CefSharp.PostMessage` or `cefSharp.postMessage` with the default binding names. The control raises `JavascriptMessageReceived` on the thread pool. The frame wrapper can already be disposed when the event runs. Read the message payload independently of the frame.

The shared resource fixture returns a custom status, headers and a UTF-8 body in multiple reads. Uploads cover byte and file bodies, progress, header replacement and rejection of changes to a read-only response.

The shared checks exercise time conversion, reference counting and DevTools observer disposal. They also verify child V8 context creation and release, focused inputs and uncaught JavaScript exceptions on the CEF UI thread. Set a positive `UncaughtExceptionStackSize` before initialization to capture V8 frames.

### Managed renderer callbacks

A [custom managed subprocess](runtime-binding.md#custom-managed-subprocesses) can supply an `IRenderProcessHandler`. The handler receives WebKit initialization and main-world context callbacks on the renderer thread. Use the supplied browser, frame and `IV8Context.Execute` only during the callback. A stale or cross-thread context returns false. Script failures return a `V8Exception`. Native sandbox helpers do not load managed handlers.

### Control behavior

Windowless WPF and OffScreen expose accessibility values, including nested dictionaries and lists. The native WinForms child window has no windowless accessibility handler. The shared browser checks cover duplicate frame names, child POST navigation, frame removal, source retrieval, title callbacks, browser settings defaults, automatic disposal and frame rate. The [settings probes](build-and-test-details.md#api-behavior-evidence) distinguish configured values from effective behavior. In the Windows desktop comparison, requesting 23px left the default at 16px. Changing the isolated profile preference to 27px changed the layout. The fixed and minimum sizes and standalone image fit also remained unchanged. Web SQL was unavailable with either database setting, while IndexedDB supported reads and writes. Windowless frame limits do not throttle native WinForms refresh. Chrome-only bubbles have no independent surface in the tested embedded configuration. Windows desktop comparisons also check focused element attributes, navigation history, child scripts and content visitors.

## API comparisons

The [verified member list](../contracts/158.0.70/verified-members.json) associates each Windows member with a comparison in `contracts.json`. `Contracts` validates member identities by assembly asset and metadata token and writes `api-coverage.json` alongside the production Runtime binding report. `WindowsControls` compares behavior in separate official and replacement processes and writes the evidence from the desktop session.

| Behavior | Windows WPF | .NET 8 OffScreen |
| --- | --- | --- |
| Global APIs | CEF URL parsing, MIME mappings, version and hash queries, logging, crash keys, command IDs and cross-origin exceptions | The shared fixture checks these calls and the UI, IO and background file schedulers. A loopback fetch without a CORS response header remains blocked in both Windows implementations. |
| Startup and schemes | Application callbacks, external pumping and replacement native loop shutdown | The shared fixture loads a custom scheme page and checks its origin, user agent, JavaScript flags and cookie. See [console message loop settings](runtime-binding.md#windowless-console-host) for each platform. |
| Process relaunch | Synchronous and asynchronous early exit, `Cef.GetExitCode()`, context initialization and relaunch callbacks on the CEF UI thread | Read the exit code on the initializing thread when `Cef.Initialize` returns false. |
| Windows and popups | WPF and WinForms check script popups, cancellation, adoption by another control and independent closure. Windows also checks HWND reparenting and native DevTools. | Native window operations require Windows. |
| Search and printing | Case-sensitive results and a single-page PDF with a content stream | Dialog cancellation was tested separately from paper output, which remains unverified. |
| Menus and dialogs | Submenu state, accelerator lookup, cancellation, deferred command selection, repeated prompt completion, deferred file cancellation and save selection | Windows OffScreen also checks auto-resize bounds, denied geolocation and the page exit prompt. Native file picker interaction remains unverified. |
| Drag and drop | Enter, move, leave and drop with text transfer | The shared check clones file paths, Unicode text, HTML and links. WPF checks a read-only browser drag source, image scale, PNG, JPEG and bitmap data. External drag sources remain unverified. |
| Media and input | Fake microphone denial, audio parameters, samples, stream stop, shortcut interception and touch coordinates | Disconnecting the audio utility triggers a capture error. A new stream delivers samples. Hardware prompts remain unverified. |
| Keyboard and IME | WPF text cursor on editor hover, both `SendKeyEvent` overloads, set, commit, cancel and finish composition, and character bounds on a focused editor | No desktop input surface |
| Script and binding | Scalar and nested results, async Promise and object invocation, callbacks and their lifetimes | The console host verifies the binding API, pending Promises, callback lifetime, navigation, timeouts and denied origins. |
| Request contexts | Shared and isolated storage, preference changes and observers, site settings, host resolution and connection cleanup | The same checks run on the console host. Separate processes verify cookie persistence after restart. |
| Requests | Cookie filters, redirects, response filtering, resource selection, asynchronous reads and range requests | The console host also checks byte and file uploads, HTTP authentication, TLS decisions, declining a client certificate and renderer termination. |
| Downloads | Handler approval and denial, direct start, deferred save, pause, resume and cancel | `IBrowserHost.StartDownload` submits the request. The handler reports progress and completion. The console host verifies approval, denial, pause, resume, cancellation, terminal counts, file hashes and deferred callback release on close. |
| DevTools | Typed client, raw messages, JSON and dictionary arguments, errors, events and PNG capture | The official client handles concurrent commands, protocol errors, event subscriptions and screenshots. A caller can cancel its wait. Closing the browser settles pending commands with a protocol error. |

The shared binding checks exercise the managed repository, method queue, interceptors and callback factory. The DevTools checks observe initial attachment, raw and typed events, handler errors and removal. The shared OffScreen fixture checks 25 commands and five events across Browser, DOM, Memory, Network, Page, Performance, Runtime and Target. It verifies observer detachment on target closure. Other protocol members still need browser evidence. Windowless controls support external frame scheduling. Windows can deliver a shared texture through `OnAcceleratedPaint`. Open the borrowed handle during the callback and copy the texture before returning. Software rendering may deliver CPU pixels instead. Linux and macOS reject the Windows shared texture option. The full inventory records API classification separately from the verified scope above.
