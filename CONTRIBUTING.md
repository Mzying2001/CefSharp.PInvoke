# Contributing to CefSharp.PInvoke

## Report a bug or suggest a feature

Search [existing issues](https://github.com/Mzying2001/CefSharp.PInvoke/issues) before opening a new one. Use the Bug report form for reproducible problems or the Feature request form for new capabilities, including missing CefSharp APIs. When reporting a compatibility difference, include the CefSharp version and describe which behavior your application relies on.

## Build and verify locally

Use the .NET 8 SDK and PowerShell 7 on a host matching the runtime identifier (RID) you want to build. The supported build RIDs are `win-x64`, `linux-x64`, and `osx-arm64`. See the [CEF ABI guide](docs/cef-abi.md) for Python, Clang, and platform SDK requirements and [AGENTS.md](AGENTS.md#build-commands) for build and packaging commands.

From the repository root, build the backend for your host. This example is for Windows x64.

```powershell
pwsh ./eng/pinvoke/build.ps1 -Rid win-x64 -Configuration Release
```

On Windows x64, run `open-vs.bat` or `pwsh ./open-vs.ps1` from the repository root to open the solution in Visual Studio 2022 17.14 or later. The launcher locates Visual Studio, generates the CEF bindings if missing, and sets `CefRid` and `CefBindings` for the new IDE process. Build `OffScreen.Portable` or `BrowserLifecycle` individually in the IDE. Use `build.ps1` to build the .NET Framework replacement Runtime with its separate backend configuration.

Run the checks that cover the change. For example, run the ABI suite after changing interop bindings.

```powershell
pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Abi
```

- Use `Integration` for browser lifecycle, renderer, and OffScreen changes. See the verification instructions for [Windows](docs/windows-offscreen.md), [Linux](docs/linux-offscreen.md), or [macOS](docs/macos-offscreen.md).
- On Windows x64, use `Contracts` for Runtime binding, `Packaging` for the WPF NuGet package, or `WindowsControls` for the WPF control in a desktop session. See the [suite commands and prerequisites](AGENTS.md#test-commands).

## Submit a pull request

1. Fork the repository and create a topic branch from `dev`.
2. Follow [`.editorconfig`](.editorconfig), and update the relevant tests and documentation alongside behavior changes.
3. Use [Conventional Commits](AGENTS.md#git-commit-conventions) with concise English summaries. Commit production code and test changes separately.
4. Open the PR against `dev`. Explain why the change is needed, link a related issue if applicable, and report the checks you ran with their platforms and results. Mention relevant checks you could not run and any changes existing consumers need to know about.
