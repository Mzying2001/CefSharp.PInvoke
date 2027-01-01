# .NET 8 development build

This development build uses CefSharp 158.0.70, CEF 158.0.7+g8900448+chromium-158.0.8127.108, C API 999999 and renderer protocol 3.

## Changes

Windows x86 under WOW64, Windows ARM64 and Linux ARM64 join Windows x64, Linux x64 and macOS ARM64. The [private candidate feed](build-and-test-details.md#cross-platform-candidate) contains five managed packages and six Native packages.

**Application migration.** Set one `RuntimeIdentifier` before restore and explicitly reference `CefSharp.PInvoke.Native.$(RuntimeIdentifier)` at the same version as the control, including on Windows x64. Restore again when changing RIDs. See [Windows application references](runtime-binding.md#windows-packages) and [console setup](runtime-binding.md#windowless-console-host).

Windows desktop applications use the original .NETCore controls on `net8.0-windows`. The console control targets `net8.0`. The replacement Runtime preserves the official assembly identity and supports asynchronous JavaScript object registration.

## Verification

[Automated verification](offscreen-verification.md#recorded-verification-runs) covers six RIDs, including Windows switching and rollback, Linux sandboxing and ad hoc signed macOS bundles. Review [API coverage](support.md) and the [WOW64 address space limit](windows-offscreen.md) before deployment. Interactive review, distribution signing, Keychain access and release performance qualification remain open.
