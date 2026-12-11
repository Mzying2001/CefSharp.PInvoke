# OffScreen verification

The native workflow passed on commit `5ee026da6325c1d5cfa7450f9e74dd6d8100bd0f`. Each platform passed ABI comparison and the browser lifecycle suite. The Windows runner also passed Contracts and Packaging. [GitHub Actions run 48746281054](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48746281054)

| Host | Integration cases passed | Cold starts | Same-process browser cycles | Lifecycle report |
| --- | ---: | ---: | ---: | --- |
| Windows x64 | 26 | 20 | 100 | [Windows results](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48746281054/artifacts/16500623618) |
| Ubuntu 24.04 x64 | 31 | 20 | 100 | [Linux results](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48746281054/artifacts/16501376422) |
| macOS 15 arm64 | 30 | 20 | 100 | [macOS results](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48746281054/artifacts/16499869926) |

All three suites observed a real renderer handshake, navigation to the secure custom scheme, CPU BGRA pixels, and DevTools PNG capture. Repeated runs covered screenshot cancellation during browser close, shutdown timeout and retry, and compacting GC. Callback roots returned to zero and all child processes exited without forced cleanup.

The independent macOS app passed signature and framework checks, launched the renderer through its own Seatbelt helper, navigated twice, and verified full and cropped PNGs before clean shutdown. It ran on a separate macOS runner from the lifecycle bundle. [Independent app results](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/48746281054/artifacts/16500579424)

The local Windows desktop run verified the original WPF and OffScreen assemblies against the signed replacement Runtime. It checked two WPF instances, the Bitmap and PNG capture paths, and native child HWND resizing and destruction. `OnBeforeClose` ran on the CEF UI thread and Shutdown returned to the initialization STA with zero callback roots. [Windows control verification](runtime-binding.md#acceptance)

Real macOS desktop dragging is part of desktop host acceptance. Windows and Linux production sandbox configurations are part of release acceptance.

## JavaScript evaluation

Use `EvaluateScriptAsync` on the original Windows CefSharp browser or on the portable OffScreen browser after the target frame creates a V8 context. The response carries the script result or a JavaScript error with source location. The renderer waits for a returned Promise to resolve or reject. Use `EvaluateScriptAsPromiseAsync` for a script body containing `await` or `return`. A timeout cancels the managed task.

The lifecycle suite records the real renderer round trip in `contracts.json`. The `script-lifecycle` case checks caller cancellation, late responses after timeout, same-document and cross-document navigation, concurrent scripts in two browsers, and cancellation during browser close and renderer termination. It evaluates again after renderer restart and verifies zero pending scripts and callback roots on exit.

The Windows controls suite writes `results/contracts.json` with the original WPF facade's result and exception alongside the frozen official baseline for the same CEF API hash. The fixture also checks a named iframe, IIFE return values and script source location.
