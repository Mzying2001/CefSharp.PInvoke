<h1 align="center">
  <img src="assets/icons/icon-256.png" width="128" height="128" alt="">
  <br>
  CefSharp.PInvoke
</h1>

CefSharp.PInvoke is a standalone backend that calls the Chromium Embedded Framework (CEF) from .NET via P/Invoke. It includes a compatibility layer for existing CefSharp applications.

**The project is under active development.** Feature coverage and CefSharp compatibility are still incomplete.

## .NET 8 verification

[Microsoft support for .NET 8](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) ended on November 10, 2026. The pinned runtime no longer receives security updates. Consider this risk before deployment.

The [candidate feed](docs/build-and-test-details.md#cross-platform-candidate) includes Windows x64, Linux x64 and macOS arm64. Windows x86 under WOW64, Windows ARM64 and Linux ARM64 are [under verification](docs/build-and-test.md#architecture-validation). A `net8.0` console application references `CefSharp.PInvoke.OffScreen` and `CefSharp.PInvoke.Native.<rid>` at the same version. Set the RID before restore and follow the [console initialization and shutdown sequence](docs/runtime-binding.md#windowless-console-host).

Set one `RuntimeIdentifier` before restore and reference the matching `CefSharp.PInvoke.Native.$(RuntimeIdentifier)` package explicitly at the same version, including on Windows x64. Windows desktop applications target `net8.0-windows` and reference `CefSharp.PInvoke.Wpf`, `CefSharp.PInvoke.WinForms` or `CefSharp.PInvoke.OffScreen`. See the [desktop demos](docs/build-and-test.md#run-the-browser-demos) and [verified API scope](docs/support.md).

## Contributing

See [Build and test](docs/build-and-test.md) for local development and the [contribution guide](CONTRIBUTING.md) for reporting issues and submitting pull requests.

## License

CefSharp.PInvoke is licensed under the [BSD 3-Clause License](LICENSE), the same license used by CefSharp.
