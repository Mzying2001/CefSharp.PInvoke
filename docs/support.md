# Verified CefSharp API scope

## Runtime verification

The [six-RID candidate](offscreen-verification.md#recorded-verification-runs) checks the Common facade and replacement Runtime on Windows x64, x86 under WOW64 and ARM64, Linux x64 and ARM64, and macOS ARM64. Windows desktop hosts use the original CefSharp 158.0.70 .NETCore controls. The [console host](runtime-binding.md#windowless-console-host) uses the .NET 8 OffScreen control built from the same release.

### Dependency compatibility

The independent core packages contain Backend.Cef and Backend.Cef.Interop without a CefSharp dependency. The Runtime references the CefSharp interface assembly and backend. Only the desktop hosts load WindowsDesktop.

## Windows package switching

[Windows comparisons](runtime-binding.md#acceptance) check application DLLs, WPF BAML, WinForms child windows and OffScreen rendering. [Packaging](build-and-test-details.md#deployment-checks) covers Debug and framework-dependent multi-file Release on all three Windows RIDs. Each [Switch test](../tests/Switch/README.md) restores the official packages, switches to PInvoke and restores the official version again. The plugin stays identical within each test. Only win-x64 uses the archived binary. The other RIDs build it once from pinned source.

## Shared OffScreen scenario

[SharedOffScreen](../tests/Integration/SharedOffScreen) builds one .NET 8 business DLL. Each Windows RID runs it three ways, with the desktop control on the official and replacement Runtimes and with the console control on the replacement Runtime. Both Linux RIDs and macOS run the console control. Each process checks scripts, a Promise, an exception, a second document, a 320×240 PNG and a 64×40 clip.

Run `python -B eng/pinvoke/shared_offscreen.py compare <directory>` separately for source and package results. Each directory must contain 12 `shared-offscreen.json` reports. The verifier checks DLL and page hashes, control and Runtime identity, script results, decoded pixels, geometry and shutdown. See [allowed platform and PNG differences](../tests/Integration/SharedOffScreen/platform-differences.json).

The host probes compare process callbacks, popup ownership, close order, wrapper disposal, window configuration, DevTools, search and command handling. Closing a native browser and disposing its cached host wrapper are separate operations. Disposing the host does not close the browser. Keep the host alive while its control still needs it.

Window message and HWND checks use Win32 on Windows. Linux and macOS probe rejection without side effects. A platform exception alone does not establish equivalent behavior. Dictionary checks require a distinct persisted word per control. Disabled commands and a spelling check with no active misspelling do not prove their positive effects.

## Automated desktop verification

Automation checks Windows popup geometry and hit testing at 96 and 144 DPI and macOS dragging via CoreGraphics. Windows visual sign-off and physical dragging on Apple Silicon still require [interactive review](../tests/Gui/README.md#interactive-review).

## Member-level evidence

[CI at `b53bc96`](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/53119317724) verified **678 of 682 direct members** and **98 of 102 interfaces**. A member counts globally only when every applicable host passes. The table groups identical results across 15 host configurations. Counts are per configuration, excluding inapplicable members. No host reported partial or missing implementations in this comparison. See [coverage reproduction](build-and-test-details.md#replay-coverage-locally).

| Control | Architectures | Verified members | Pending | Verified interfaces |
| --- | --- | ---: | ---: | ---: |
| Linux .NET 8 OffScreen | x64, ARM64 | 642/643 | 1 | 93/94 |
| macOS .NET 8 OffScreen | ARM64 | 642/642 | 0 | 94/94 |
| Windows .NET 8 and desktop OffScreen | x64, x86, ARM64 | 644/646 | 2 | 92/94 |
| Windows WPF | x64, x86, ARM64 | 663/665 | 2 | 97/99 |
| Windows WinForms | x64, x86, ARM64 | 604/604 | 0 | 92/92 |

CI lacks Linux print cancellation and Windows accelerated paint observations on the affected controls. [Earlier supplemental checks](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52748913538) at `aada017` covered those cases locally on x64. The current CI totals exclude those results.

All 30 `IBrowserSettings` members passed, including comparisons of 27 writable properties. The hosts also verified spelling replacement, recovery after an audio utility disconnect and both `IBrowserHost.SendKeyEvent` overloads. On Linux and macOS, `IWindowInfo.SetAsChild(IntPtr)` requires an unavailable Windows HWND. Explicit bounds and `SetAsPopup` store metadata, but creating a native child or popup from it requires Windows.

### Declaration evidence

Production consumers resolved 143/143 Runtime references on Windows and 141/141 on each other RID. The Runtime comparison found no unmatched declarations. Of 19,160 public entries, 1,545 link directly to a caller or implementation. The separate declaration report still lists 3,061 pending entries, including 2,083 methods. In that report, another 828 entries have proxy evidence only and 838 have serialization samples only. The eight static review candidates per RID cover two settings lifetime properties, the base wrapper constructor, four managed settings or snapshot disposal hooks and the macOS source visitor. The frame releases its own reference independently. The OffScreen fixture verifies that disposing the host wrapper twice leaves the browser valid and rejects subsequent host calls.

The separate [supplemental Windows review](build-and-test-details.md#additional-windows-model-checks) covered the pending declarations and serialization samples in the earlier baseline. It found no outstanding paired differences. Both runtimes throw `NullReferenceException` when reading `UrlRequest.RequestStatus` after `Dispose(true)`.

Of 219 events tested with injected streams, 179 also reached typed subscribers during browser activity. The remaining 40 events and the proxy-only `Browser.Crash` method have [reviewed delivery limitations](build-and-test-details.md#reconcile-the-supplemental-evidence). These observations do not establish direct native delivery on all six RIDs.

### Browser behavior

Real WinForms and WPF popups report address and loading changes to their handlers. The parent control retains its own address. WinForms also verifies page focus and blur when focus moves between the browser and a sibling control, and checks parent window movement delivery, unsubscription and hook release.

The shared request checks cover header replacement, referrer policy, request classification, wrapper identity, post elements and disposal. After the first non-null `IRequest.PostData` read, assigning another body changes the submitted data but leaves the cached wrapper in place, even after that wrapper is disposed. The frame navigation fixture checks the submitted bytes against the loopback response.

The shared probes cover downloads, file selection, JavaScript dialogs, PDF generation, media requests and permission prompts. Linux requires Xvfb for prompt delivery. See [Linux console browser](linux-offscreen.md#console-browser).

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
