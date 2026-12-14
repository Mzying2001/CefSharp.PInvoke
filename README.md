# CefSharp.PInvoke

CefSharp.PInvoke is a standalone backend that calls the Chromium Embedded Framework (CEF) from .NET via P/Invoke. It includes a compatibility layer for existing CefSharp applications.

**The project is under active development.** Feature coverage and CefSharp compatibility are still incomplete.

## .NET 8 verification

See [Build and test](docs/build-and-test.md) for the independent core, Runtime contracts and Windows desktop comparisons. For Windows x64, [build a local feed](docs/build-and-test.md#pack) and reference one of `CefSharp.PInvoke.Wpf`, `CefSharp.PInvoke.WinForms` or `CefSharp.PInvoke.OffScreen` from a `net8.0-windows` application. [Run the demos](docs/build-and-test.md#run-the-browser-demos) to exercise the desktop packages. The [verified scope](docs/support.md) distinguishes direct Runtime calls from the separate portable browser tests.

## Contributing

See [Build and test](docs/build-and-test.md) for local development and the [contribution guide](CONTRIBUTING.md) for reporting issues and submitting pull requests.

## License

CefSharp.PInvoke is licensed under the [BSD 3-Clause License](LICENSE), the same license used by CefSharp.
