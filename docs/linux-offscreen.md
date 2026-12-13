# Linux CEF OffScreen

The `linux-x64` browser host and helper are .NET 8 apphosts. They preserve the original UTF-8 `argc`/`argv` from `/proc/self/cmdline` and load the locked CEF distribution beside the executable. Startup holds the copied arguments through `cef_execute_process` in children and through Shutdown in the browser. The browser uses CEF's separate UI thread and shuts down on the initialization thread.

The loopback fixture uses the unsandboxed `--no-zygote` process model. Both dedicated and same-entry renderers launch as fresh apphosts under `--ozone-platform=x11` with Xvfb. The independent no-display case uses `--ozone-platform=headless` with `DISPLAY` and `WAYLAND_DISPLAY` unset. The X11 experiment under those same no-display conditions exits at CEF initialization. Sandbox-enabled deployment has separate acceptance requirements.

On WSL2 Ubuntu 24.04 x64, the non-root user could create user, PID and network namespaces, and the kernel supported seccomp filters. In the unsandboxed zygote comparison, Chromium started zygote processes but failed to receive the child ping and exited after GPU process launch failures. With the namespace sandbox enabled and the setuid sandbox disabled, the zygote exited during startup. Both runs ended before a managed renderer handshake, leaving the forked CLR and GC path unverified.

## Portable browser

[CefSharp.OffScreen.Portable](../src/OffScreen.Portable/OffScreen.Portable.csproj) provides `CefSharp.OffScreen.ChromiumWebBrowser` for Linux x64. Start the process with `OffScreenHost.Run`, which locates the companion helper and selects X11 or headless Ozone. The browser supports URL navigation, async disposal, and `CaptureScreenshotAsync(CaptureScreenshotFormat?, int?, Viewport?)`. The screenshot signature uses the locked official CefSharp types. Viewport clipping is supported within the host's fixed bounds at scale 1. The Linux NuGet package starts an independent native CEF subprocess with the Chromium sandbox enabled. It requires a non-root session with user namespaces and seccomp. The Packaging suite checks the renderer namespace PID against the host process tree and verifies seccomp filtering and no-new-privileges. A source build can still use the managed helper for comparison.

`CaptureScreenshotAsync` obtains encoded bytes through DevTools `Page.captureScreenshot`. The standalone host checks the returned image separately from CPU BGRA delivered through `OnPaint`. The screenshot observer is released on completion, cancellation or browser close.

Portable OffScreen on Linux and macOS exposes `DownloadHandler` and `StartDownloadAsync`. The Task completes after CEF receives the start request. Observe completion and cancellation through the handler. Supply an explicit path to `IBeforeDownloadCallback.Continue` for headless use. As with request handlers, the callback receives a scoped browser and a null `IWebBrowser` control.

Use `ExecuteDevToolsMethodAsync` for a JSON result and subscribe to `DevToolsEvent` for notifications on the CEF UI thread. Pass an optional timeout or cancellation token to control the pending result. Disposal cancels pending results. See the [verified API scope](support.md).

## Verification

Use `pwsh ./eng/pinvoke/verify.ps1 -Rid linux-x64 -Suite Gui` or `python3 eng/pinvoke/verify_linux_integration.py --gui` for just the Xvfb rendering and popup checks. See [desktop checks](../tests/Gui/README.md) for the scope of these results.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid linux-x64 -Suite Integration` with the .NET 8 SDK, Clang, Python 3.12, Xvfb, xauth and the CEF shared-library dependencies listed in the Linux CI job. Without PowerShell, run `python3 eng/pinvoke/verify_linux_integration.py`. Use `--stability` to include 20 cold starts and 100 create/close cycles or `--stability-only` to run just these checks. CI uses `--exclude-gui` for basic integration and runs the Xvfb geometry and popup checks in GUI Tests. Add `--experiments` to record the zygote, namespace sandbox and X11-without-display comparisons. Under WSL2, `--output` can point to the Linux filesystem for the installation and profiles.

The suite publishes the host with a real executable helper and installs CEF binaries, locales, and the V8 snapshot. It checks the original UTF-8 argument vector, loopback navigation, renderer PID and executable, copied BGRA pixels at 1× and 2×, decoded PNG colors, clipping, callback roots and shutdown. The popup case opens and dismisses an HTML select, then compares view-space bounds with the separate BGRA popup buffer at 2× scale. Repeated runs cover close from a CEF callback, cancellation of an overlapping screenshot, a shutdown wait timeout followed by successful shutdown, and compacting GC. Each run records the launch flags, process roles, `integration.trx`, screenshot files, and CEF and Xvfb logs under `artifacts/linux-x64/integration/<run>/` by default.
