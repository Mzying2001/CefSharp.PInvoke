# Linux CEF OffScreen

The `linux-x64` browser host and helper are .NET 8 apphosts. They preserve the original UTF-8 `argc`/`argv` from `/proc/self/cmdline` and load the locked CEF distribution beside the executable. Startup holds the copied arguments through `cef_execute_process` in children and through Shutdown in the browser. The browser uses CEF's separate UI thread and shuts down on the initialization thread.

The loopback fixture uses the unsandboxed `--no-zygote` process model. Both dedicated and same-entry renderers launch as fresh apphosts under `--ozone-platform=x11` with Xvfb. The independent no-display case uses `--ozone-platform=headless` with `DISPLAY` and `WAYLAND_DISPLAY` unset. The X11 experiment under those same no-display conditions exits at CEF initialization. Sandbox-enabled deployment has separate acceptance requirements.

On WSL2 Ubuntu 24.04 x64, the non-root user could create user, PID and network namespaces, and the kernel supported seccomp filters. In the unsandboxed zygote comparison, Chromium started zygote processes but failed to receive the child ping and exited after GPU process launch failures. No managed renderer handshake was observed in that comparison, so the forked CLR and GC path remains unverified.

## Verification

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid linux-x64 -Suite Integration` with the .NET 8 SDK, Clang, Python 3.12, Xvfb, xauth and the CEF shared-library dependencies listed in the Linux CI job. Without PowerShell, run `python3 eng/pinvoke/verify_linux_integration.py`. Add `--experiments` to record the zygote and X11-without-display comparisons. Under WSL2, `--output` can point to the Linux filesystem for the installation and profiles.

The suite publishes the host with a real executable helper and installs CEF binaries, locales, and the V8 snapshot. It verifies loopback navigation, the renderer PID and executable, copied BGRA pixels, callback roots and shutdown. Each run records launch flags, process roles, `integration.trx`, and CEF and Xvfb logs under `artifacts/linux-x64/integration/<run>/` by default.
