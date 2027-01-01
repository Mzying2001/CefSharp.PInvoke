# .NET 8 development build

The backend uses CefSharp 158.0.70, CEF 158.0.7+g8900448+chromium-158.0.8127.108, C API 999999 and renderer protocol 3. CI assembles a private eleven-package feed for verification.

## Changes

The backend, helper and replacement Runtime target net8.0. The Windows desktop fixtures use net8.0-windows and the original .NETCore WPF, WinForms and OffScreen assemblies. The Runtime preserves the official assembly identity and supports asynchronous JavaScript object registration. See the [Runtime binding checks](runtime-binding.md) and [verified API scope](support.md).

## Verification

Use the [build and test commands](build-and-test.md) on the corresponding host. The Runtime workflow checks native ABI, core package consumption, managed bindings and browser lifecycle. Windows compares frozen desktop applications and control behavior in separate processes. A single .NET 8 business assembly runs on the desktop and console controls across Windows, Linux and macOS. Package checks include Windows switching and rollback, Linux sandboxing and ad hoc signed macOS bundles. Distribution signing, Keychain access and release performance qualification remain unverified.
