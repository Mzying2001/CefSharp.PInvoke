# OffScreen verification

See [Build and test](build-and-test.md#test) for current commands and [verified API scope](support.md) for coverage.

The current candidate compares twelve executions of one shared business assembly across six RIDs. The historical runs below cover only the architectures listed for each run.

## Recorded verification runs

[GitHub Actions run 53119317724](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/53119317724) passed all 45 jobs at `b53bc96`. The six hosts verified 11 packages, 36 deployments and nine Windows package switches with rollback. The shared assembly passed all 12 scenarios from source and all 12 from packages. The win-x64 GUI job timed out opening a second context menu and passed on retry at the same commit. Interactive review remains pending.

The ten-minute WOW64 stress test completed 1,387 cycles and 22,192 script calls with a minimum browser lifetime of 400 ms. See the [address space limit](windows-offscreen.md) for faster renderer turnover.

[GitHub Actions run 52933182840](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840) checked commit `3b14d35` with CefSharp 158.0.70. All three platforms passed ABI comparison, independent core package consumption, Runtime contracts and basic browser integration. The [final verification](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163897572693) checked the candidate packages, deployment reports and host results.

| Host | Basic integration | Package deployment | Failure scenarios | Dependency checks |
| --- | ---: | --- | ---: | ---: |
| Windows x64 | [Passed](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163881007834) | [Debug and Release for three desktop controls and the console host](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163885554669) | 5 | 26 |
| Ubuntu 24.04 x64 | [Passed](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163881007782) | [Four publish modes with the native sandboxed helper](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163885554789) | 6 | 8 |
| macOS 26 arm64 | [Passed](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163881007756) | [Four ad hoc signed application bundles with Seatbelt](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163885554736) | 7 | 8 |

The [console fixture](../tests/Integration/OffScreenHost/ConsoleApplication.cs) waits for `OnContextInitialized` before starting browser work. The shared fixtures check outgoing Cookie headers, request interception, custom resource reads and JavaScript binding against the loopback origin. The [shared scenario](support.md#shared-offscreen-scenario) passed in five processes with the same business DLL in both the [source comparison](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163885184852) and the [package comparison](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/52933182840/job/163891877270). The official Windows control and Runtime provide the baseline. The fixtures require zero callback roots on shutdown.

The local Windows desktop run verified the original WPF and OffScreen assemblies against the signed replacement Runtime. It checked two WPF instances, the Bitmap and PNG capture paths, and native child HWND resizing and destruction. `OnBeforeClose` ran on the CEF UI thread and Shutdown returned to the initialization STA with zero callback roots. [Windows control verification](runtime-binding.md#acceptance)

Physical desktop review is separate from automated host verification.

## Lifecycle measurements

The standalone Stability suite runs the Windows lifecycle host under the distribution bootstrap and uses the native child under Linux. Without `-Performance`, Stability also checks sandboxed custom schemes on both platforms, renderer restart and callback cancellation on Windows, and headless rendering on Linux. The Integration suite keeps the managed subprocess for comparison. The Windows WPF performance comparison uses the packaged Release host.

The repeated case records the first matching paint and HTTP navigation from browser creation, plus the host process working set, CPU time, managed allocations, live managed memory estimate and callback roots after each close. The stress case runs for ten minutes using a monotonic clock. Each browser evaluates eight concurrent scripts on each of two documents, cancels a pending Promise on navigation and alternates screenshot and Promise races on close. Every tenth cycle forces a compacting GC.

The win-x86 stress process keeps each browser open for at least 400 ms from the creation request to limit renderer churn to 1,500 cycles in ten minutes within the [WOW64 address space limit](windows-offscreen.md). This run uses the default compositor. Its throughput is not comparable to unpaced stress results. Cold starts and the 100-cycle run remain unpaced. The journal records virtual memory alongside the working set.

Both cases flush each completed sample to `samples.jsonl`. Only the fixed-length case keeps the samples in `cycles.json`. The stress summary records the count and elapsed time so the measurement process does not retain a growing sample list.

### Historical measurements

[Native stability results at `e77f215`](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926) cover 20 cold starts and 100 browser lifetimes per host. Each ten-minute stress run ended with zero callback roots, pending scripts and surviving helpers. RSS slopes exclude the first ten cycles and describe the host process.

| Stress evidence | Browser cycles | JS evaluations | First paint P95 | RSS slope (bytes/cycle) |
| --- | ---: | ---: | ---: | ---: |
| [Windows x64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16676848450) | 9,232 | 147,712 | 30.1 ms | -7,310 |
| [Ubuntu x64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16676219580) | 7,947 | 127,152 | 35.9 ms | 16,267 |
| [macOS arm64](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926/artifacts/16677172983) | 3,063 | 49,008 | 285.9 ms | -3,726 |

The [Windows WPF profile](../tests/Switch/evidence/win-x64/performance-profile.json) defines 20 cold starts and 100 browser cycles per backend. First paint starts at browser construction. The RSS fit uses cycles 11 through 100. The [repeatability check](build-and-test-details.md#performance-measurements) compares each replacement with the official run from the same pair. These historical measurements at `e77f215` show official / replacement values.

| Metric | Pair 1 | Pair 2 | Pair 3 |
| --- | ---: | ---: | ---: |
| Cold first paint P95 (ms) | 313.30 / 218.39 | 305.00 / 197.84 | 292.13 / 199.60 |
| Warm first paint P95 (ms) | 58.98 / 29.87 | 59.23 / 31.27 | 60.84 / 30.19 |
| Warm RSS slope (bytes/cycle) | 27,708 / 29,120 | 27,185 / 31,321 | 25,115 / 25,175 |
| Warm CPU (ms/cycle) | 40.62 / 39.93 | 38.72 / 41.32 | 37.67 / 38.54 |
| Warm allocation (bytes/cycle) | 271,701 / 311,387 | 266,786 / 311,387 | 266,604 / 311,387 |
| Peak live wrappers | 0 / 1 | 0 / 1 | 0 / 1 |

## JavaScript evaluation

Use `EvaluateScriptAsync` on the desktop or console browser after the main frame has a V8 context. The response carries the script result or a JavaScript error with source location. The renderer waits for a returned Promise to resolve or reject. Use `EvaluateScriptAsPromiseAsync` for a script body containing `await` or `return`. A supplied timeout covers both context readiness and evaluation and cancels the managed task.

Use `JavascriptObjectRepository.Register(name, value, isAsync: true, options)` to expose managed methods through `await cefSharp.bindObjectAsync(name)`. Configure the repository before browser creation. Set `automaticallyCreateBrowser: false` on the OffScreen control, configure its repository and call `CreateBrowser`. Set `CefSharpSettings.ConcurrentTaskExecution` before constructing the browser when bound methods return `Task`. JavaScript functions passed to managed code implement `IJavascriptCallback`. Dispose retained callbacks when they are no longer needed. A callback's execution context ends with its document, renderer, or browser. Bound object descriptors are cached per browser in the renderer. The origin allowlist applies to the binding API and automatic legacy binding. The Windows WCF binding mode is pending.

The browser and helper use renderer protocol v3. The lifecycle suite rejects a v2 handshake and records the renderer round trip in `contracts.json`. The `script-lifecycle` case checks timeout and cancellation, same-document and cross-document navigation, concurrent scripts in two browsers, callback cancellation during close, and rebinding after renderer termination. Exit checks require zero pending scripts, callback roots, and child processes. The shared fixture records binding and origin checks in `binding.json`. WindowsControls runs the same WPF fixture in separate official and replacement processes and compares their Promise and binding reports.

The Windows controls suite writes `results/contracts.json` with the original WPF facade's result and exception alongside the frozen official baseline for the same CEF API hash. The fixture also checks a named iframe, IIFE return values and script source location.
