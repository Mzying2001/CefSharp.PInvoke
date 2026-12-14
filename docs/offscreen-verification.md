# OffScreen verification

[GitHub Actions run 49287077137](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137) checked commit `6f01075` with CefSharp 158.0.70. All three platforms passed ABI comparison, independent core package consumption, Runtime contracts and basic browser integration. The package jobs restored the same eight packages on clean runners.

| Host | Basic integration | Package deployment | Failure scenarios | Dependency checks |
| --- | ---: | --- | ---: | ---: |
| Windows x64 | [7/7](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151644896569) | [Debug and Release for three desktop controls and the console host](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151655538594) | 5 | 26 |
| Ubuntu 24.04 x64 | [8/8](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151644896602) | [Four publish modes with the native sandboxed helper](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151655538503) | 6 | 8 |
| macOS 15 arm64 | [6/6](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151644896605) | [Four ad hoc signed application bundles with Seatbelt](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151655538556) | 7 | 8 |

Inside `OffScreenHost.Run`, create isolated or shared `RequestContext` instances and pass them to the browser constructor. The shared fixtures check outgoing Cookie headers, request interception, custom resource reads and JavaScript binding against the loopback origin. The [shared scenario](support.md#shared-offscreen-scenario) passed in five processes with the same business DLL in both the [source comparison](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151655050306) and the [package comparison](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49287077137/job/151660084423). The official Windows control and Runtime provide the baseline. The fixtures require zero callback roots on shutdown.

The local Windows desktop run verified the original WPF and OffScreen assemblies against the signed replacement Runtime. It checked two WPF instances, the Bitmap and PNG capture paths, and native child HWND resizing and destruction. `OnBeforeClose` ran on the CEF UI thread and Shutdown returned to the initialization STA with zero callback roots. [Windows control verification](runtime-binding.md#acceptance)

See the [verified Runtime scope](support.md#runtime-verification) for current application coverage. Physical desktop review is separate from automated host verification.

## Lifecycle measurements

The standalone Stability suite runs the Windows lifecycle host under the distribution bootstrap and uses the native child under Linux. Without `-Performance`, Stability also checks sandboxed custom schemes on both platforms, renderer restart and callback cancellation on Windows, and headless rendering on Linux. The Integration suite keeps the managed subprocess for comparison. The Windows WPF performance comparison uses the packaged Release host.

The repeated case records the first matching paint and HTTP navigation from browser creation, plus the host process working set, CPU time, managed allocations, live managed memory estimate and callback roots after each close. The stress case runs for ten minutes using a monotonic clock. Each browser evaluates eight concurrent scripts on each of two documents, cancels a pending Promise on navigation and alternates screenshot and Promise races on close. Every tenth cycle forces a compacting GC.

Both cases flush each completed sample to `samples.jsonl`. Only the fixed-length case keeps the samples in `cycles.json`. The stress summary records the count and elapsed time so the measurement process does not retain a growing sample list.

[Native stability results at `e77f215`](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926) cover 20 cold starts and 100 browser lifetimes per host. Each ten-minute stress run ended with zero callback roots, pending scripts and surviving helpers. RSS slopes exclude the first ten cycles and describe the host process.

| Stress evidence | Browser cycles | JS evaluations | First paint P95 | RSS slope (bytes/cycle) |
| --- | ---: | ---: | ---: | ---: |
| [Windows x64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16676848450) | 9,232 | 147,712 | 30.1 ms | -7,310 |
| [Ubuntu x64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16676219580) | 7,947 | 127,152 | 35.9 ms | 16,267 |
| [macOS arm64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16677172983) | 3,063 | 49,008 | 285.9 ms | -3,726 |

The [Windows WPF profile](../tests/Switch/evidence/win-x64/performance-thresholds.json) applies only to the recorded desktop. The first 158 series exceeded CPU limits in all pairs, RSS in the first two and allocation in the last two. A separate deployment at `e77f215` passed all six limits in three consecutive pairs. Each backend ran 20 cold starts and 100 browser cycles per pair. First paint starts at browser construction. The RSS fit uses cycles 11 through 100. Each cell lists official / replacement values from the passing series.

| Metric | Pair 1 | Pair 2 | Pair 3 | Replacement limit |
| --- | ---: | ---: | ---: | ---: |
| Cold first paint P95 (ms) | 313.30 / 218.39 | 305.00 / 197.84 | 292.13 / 199.60 | 400 |
| Warm first paint P95 (ms) | 58.98 / 29.87 | 59.23 / 31.27 | 60.84 / 30.19 | 135 |
| Warm RSS slope (bytes/cycle) | 27,708 / 29,120 | 27,185 / 31,321 | 25,115 / 25,175 | 32,768 |
| Warm CPU (ms/cycle) | 40.62 / 39.93 | 38.72 / 41.32 | 37.67 / 38.54 | 45 |
| Warm allocation (bytes/cycle) | 271,701 / 311,387 | 266,786 / 311,387 | 266,604 / 311,387 | 320,000 |
| Peak live wrappers | 0 / 1 | 0 / 1 | 0 / 1 | 1 |

The [repeatability check](build-and-test.md#performance) keeps each series intact. The desktop results show variability across runs, and the cause remains undetermined.

## JavaScript evaluation

Use `EvaluateScriptAsync` on the desktop or console browser after the main frame has a V8 context. The response carries the script result or a JavaScript error with source location. The renderer waits for a returned Promise to resolve or reject. Use `EvaluateScriptAsPromiseAsync` for a script body containing `await` or `return`. A supplied timeout covers both context readiness and evaluation and cancels the managed task.

Use `JavascriptObjectRepository.Register(name, value, isAsync: true, options)` to expose managed methods through `await cefSharp.bindObjectAsync(name)`. Configure the repository before browser creation. Set `automaticallyCreateBrowser: false` on the OffScreen control, configure its repository and call `CreateBrowser`. Set `CefSharpSettings.ConcurrentTaskExecution` before constructing the browser when bound methods return `Task`. JavaScript functions passed to managed code implement `IJavascriptCallback`. Dispose retained callbacks when they are no longer needed. A callback's execution context ends with its document, renderer, or browser. Bound object descriptors are cached per browser in the renderer. The origin allowlist applies to the binding API and automatic legacy binding. The Windows WCF binding mode is pending.

The browser and helper use renderer protocol v3. The lifecycle suite rejects a v2 handshake and records the renderer round trip in `contracts.json`. The `script-lifecycle` case checks timeout and cancellation, same-document and cross-document navigation, concurrent scripts in two browsers, callback cancellation during close, and rebinding after renderer termination. Exit checks require zero pending scripts, callback roots, and child processes. The shared fixture records binding and origin checks in `binding.json`. WindowsControls runs the same WPF fixture in separate official and replacement processes and compares their Promise and binding reports.

The Windows controls suite writes `results/contracts.json` with the original WPF facade's result and exception alongside the frozen official baseline for the same CEF API hash. The fixture also checks a named iframe, IIFE return values and script source location.
