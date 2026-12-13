# .NET 8 development build

The backend uses CefSharp 158.0.70, CEF 158.0.7+g8900448+chromium-158.0.8127.108, C API 999999 and renderer protocol 3. The current build is for direct verification. There is no candidate NuGet feed.

## Changes

The backend, helper and replacement Runtime target net8.0. The Windows desktop fixtures use net8.0-windows and the original .NETCore WPF, WinForms and OffScreen assemblies. The Runtime preserves the official assembly identity and supports asynchronous JavaScript object registration. See the [Runtime binding checks](runtime-binding.md) and [verified API scope](support.md).

## Verification

Use the [build and test commands](build-and-test.md) on the corresponding host. The Runtime workflow checks native ABI, core package consumption, managed bindings and browser lifecycle. Windows compares frozen desktop applications and control behavior in separate processes. Linux and macOS browser integration uses the independent portable implementation. Browser initialization through the replacement Runtime on those platforms, package deployment, switching and performance qualification remain unverified.
