# 158.0.70-preview.1

This preview is available through the [local pack command](build-and-test.md#pack). It targets CefSharp 158.0.70 with CEF `158.0.7+g8900448+chromium-158.0.8127.108`, C API `999999` and renderer protocol `3`. The [support matrix](support.md#preview-packages) lists the exact platform hashes and package names.

| Target | Host | Deployment |
| --- | --- | --- |
| net462 / win-x64 | WPF, WinForms, OffScreen | Rebuild the SDK project with the matching control packages. Run the original executable name. |
| net8.0 / linux-x64 | Portable OffScreen | Deploy the complete publish directory. Permit user namespaces and seccomp for the non-root host and helper. |
| net8.0 / osx-arm64 | Portable OffScreen | Deploy the entire app bundle. The preview uses ad hoc signing. |

## Changes

This release pairs the independent core `0.1.0-preview.2` with a separate CefSharp 158 contract profile. The [upgrade comparison](../tests/Switch/evidence/cefsharp-158.0.70.json) records 47 additions and 32 removals in the extracted public surface, including version constants and DevTools signatures. Applications using generated DevTools APIs should review changes such as `DebuggerClient.StepOverAsync`. The Windows Runtime reference count is unchanged. On macOS, cancellation now takes precedence over a late screenshot callback during browser shutdown.

Windows Release builds and publishes use the CEF distribution bootstrap. NuGet installs the native client, `Backend.Entry.dll`, `chrome_elf.dll`, the `.managed.exe` payload and the `.exe.cef` sidecar. Debug retains the managed .NET 8 helper. Windows Release and packaged Linux use native CEF child processes for the sandbox. The browser backend remains in C#.

**Windows security consideration.** The .NET Framework CLR failed during exception handling under the upstream CET-compatible bootstrap on Windows 10. The packer checks the original hashes and clears the CET compatibility flag on the unsigned net462 launcher copies only. These launchers give up the hardware shadow stack opt-in. The CEF renderer sandbox stays enabled. See [launcher provenance](windows-offscreen.md) and `launcher-origin.json`.

The Windows Runtime adds request creation, POST data, URL request callbacks, uncaught exception stack limits, subframe context notifications and same-document address changes. It supports browser process relaunch callbacks and `Cef.GetExitCode()`. The production binding probe resolves 252 of 295 references. The remaining 43 are outside the verified scope. See [Runtime binding](runtime-binding.md) before adopting the preview.

## Verification

[Full CI at `e77f215`](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/49115158926) passed all 17 jobs, including 11 clean deployments, 16 injected faults, 26 dependency checks, the Windows package round trips and the packaged control comparison. The `shared-comparison` artifact contains `release-verification.json` with per-platform results and evidence digests.

The [stability runs](offscreen-verification.md#lifecycle-measurements) completed 20,242 browser cycles and 323,872 JavaScript evaluations across three ten-minute sessions. On the reference Windows desktop, the first WPF series exceeded CPU, RSS and allocation limits. All three consecutive comparisons in the second series passed the six original limits. Performance variability remains a risk. CI reports performance on other machines and enforces clean shutdown everywhere.

[MonkeySharp Demo](../tests/Switch/README.md#business-application) at `f6cb75e76955b61871980e7d363bad37a78d75ea` passed all 92 smoke assertions in each of three isolated Windows runs using the official packages, the preview and the restored official packages. The checks used the local feed from `e77f215`. The application source and restored dependency graph matched the originals.

macOS preview verification uses ad hoc signing, a disposable profile and a mock Keychain. Distribution signing and real Keychain access across upgrades are outside the verified preview scope. No package has been published and the default dependency remains unchanged.
