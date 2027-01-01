# Linux CEF OffScreen

The `linux-x64` and `linux-arm64` browser hosts and managed helpers are .NET 8 apphosts. They preserve the original UTF-8 `argc`/`argv` from `/proc/self/cmdline` and load the locked CEF distribution beside the executable. Startup holds the copied arguments through `cef_execute_process` in children and through Shutdown in the browser. The browser uses CEF's separate UI thread and shuts down on the initialization thread.

The loopback fixture uses the unsandboxed `--no-zygote` process model. Both dedicated and same-entry renderers launch as fresh apphosts under `--ozone-platform=x11` with Xvfb. The independent no-display case uses `--ozone-platform=headless` with `DISPLAY` and `WAYLAND_DISPLAY` unset. The X11 experiment under those same no-display conditions exits at CEF initialization. The standalone Stability suite and the packaged consumer use the native sandboxed subprocess.

On WSL2 Ubuntu 24.04 x64, the non-root user could create user, PID and network namespaces, and the kernel supported seccomp filters. In the unsandboxed zygote comparison, Chromium started zygote processes but failed to receive the child ping and exited after GPU process launch failures. With the namespace sandbox enabled and the setuid sandbox disabled, the zygote exited during startup. Both runs ended before a managed renderer handshake, leaving the forked CLR and GC path unverified.

## Console browser

Use the [console host](runtime-binding.md#windowless-console-host) and `CefSharp.OffScreen.ChromiumWebBrowser`. For windowless rendering the Runtime selects X11 when `DISPLAY` is available and headless Ozone otherwise. Set `ozone-platform` in `CefCommandLineArgs` before initialization to select the mode explicitly. On Ubuntu 24.04 with restricted user namespaces, install an AppArmor profile permitting `userns` for the application and its helper. The [CI profiles](../eng/pinvoke/runner-userns.sh) apply only to the fixture paths for a single job. The Linux NuGet package starts an independent native CEF subprocess with the Chromium sandbox enabled. It requires a non-root session with user namespaces and seccomp. The Packaging suite checks the renderer namespace PID against the host process tree and verifies seccomp filtering and no-new-privileges. A source build can still use the managed helper for comparison.

`CaptureScreenshotAsync` obtains encoded bytes through DevTools `Page.captureScreenshot`. The standalone host checks the returned image separately from CPU BGRA delivered through `OnPaint`. The screenshot observer is released on completion, cancellation or browser close.

Use `browser.GetBrowser().GetHost().StartDownload(url)` and observe the outcome through `DownloadHandler`. Supply an explicit path to `IBeforeDownloadCallback.Continue` for headless use. Use `browser.GetDevToolsClient()` for method results and events. See the [verified API scope](support.md).

Use `PrintToPdf` for file output. For `IBrowserHost.Print`, the OffScreen client supplies no custom print handler. [CEF delegates dialog selection to Chromium](https://github.com/chromiumembedded/cef/blob/8900448/libcef/browser/printing/print_dialog_linux.cc). On Ubuntu 24.04, a session bus with the XDG desktop portal and its GTK backend opened the system dialog under Xvfb. Clicking Cancel returned portal response 1 and left the isolated CUPS queue empty. Without a working dialog service, the page can still receive both print events even when printing fails. These checks cover cancellation only.

## Verification

Use the [PowerShell setup](build-and-test.md#prerequisites) for `linux-x64` or `linux-arm64`. The Python script detects the host architecture. The package checks inspect the native helper’s ELF machine, dependencies, PIE and RELRO settings on each architecture.

Use `pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Gui` or `python3 eng/pinvoke/verify_linux_integration.py --gui` for just the Xvfb rendering and popup checks. See [desktop checks](../tests/Gui/README.md) for the scope of these results.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Integration`. Without PowerShell, run `python3 eng/pinvoke/verify_linux_integration.py`. Use `--stability` to include 20 cold starts and 100 create/close cycles or `--stability-only` to run just these checks. CI uses `--exclude-gui` for basic integration and runs the Xvfb geometry and popup checks in GUI Tests. Add `--experiments` to record the zygote, namespace sandbox and X11-without-display comparisons. Under WSL2, `--output` can point to the Linux filesystem for the installation and profiles.

The suite publishes the host with a real executable helper and installs CEF binaries, locales, and the V8 snapshot. It checks the original UTF-8 argument vector, loopback navigation, renderer PID and executable, copied BGRA pixels at 1× and 2×, decoded PNG colors, clipping, callback roots and shutdown. The popup case opens and dismisses an HTML select, then compares view-space bounds with the separate BGRA popup buffer at 2× scale. Repeated runs cover close from a CEF callback, cancellation of an overlapping screenshot, a shutdown wait timeout followed by successful shutdown, and compacting GC. Each run records the launch flags, process roles, `integration.trx`, screenshot files, and CEF and Xvfb logs under `artifacts/<rid>/integration/<run>/` by default.
