# AGENTS.md

## Project Overview

CefSharp.PInvoke is a standalone CEF P/Invoke backend with a compatibility layer for existing CefSharp applications.

## Build Commands

Build the CefSharp API contract extractor with `dotnet build tools/ContractExtractor -c Release` using the .NET 8 SDK.

Build the Windows fixture with `dotnet build tests/Switch/OfficialFixture -c Release -p:Platform=x64` using the .NET Framework 4.6.2 Developer Pack.

Build the independent backend with `pwsh ./eng/pinvoke/build.ps1 -Rid <rid> -Configuration Release`. Windows x64 and Linux x64 also build the subprocess apphost. Windows x64 verifies the replacement Runtime strong name. macOS arm64 assembles the host and its helper app bundles.

Pack the independent core into a local feed with `pwsh ./eng/pinvoke/pack.ps1 -Rid <rid> -Configuration Release -Core`.

Pack the Windows x64 Common, WPF, WinForms, OffScreen and Runtime packages into a local feed with `pwsh ./eng/pinvoke/pack.ps1 -Rid win-x64 -Configuration Release`.

## Test Commands

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Abi` on a matching Windows x64, Linux x64, or macOS arm64 host. It requires Clang, the platform SDK, Python 3.12 and .NET 8. See [CEF ABI verification](docs/cef-abi.md) for input caching and reports.

Run `pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke` for the official Windows fixture. See [the Switch fixture](tests/Switch/README.md) for measurement runs and frozen inputs.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Switch` in a Windows x64 desktop session for the WPF, WinForms and OffScreen package round trips.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Contracts` for the Runtime binding probes and reference resolution report. See [Runtime binding](docs/runtime-binding.md) for evidence and coverage.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Packaging` for the Windows package manifest checks and WPF restore, publish and load check.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Integration` with .NET 8 and the Windows Desktop runtime for the independent browser lifecycle. See [Windows CEF OffScreen](docs/windows-offscreen.md) for the fixture and reports.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite WindowsControls` for official and replacement WPF, WinForms and shared OffScreen comparisons.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Gui` for Windows controls, Linux Xvfb or macOS AppKit. Add `-AutomatedDrag` on macOS arm64 to exercise a real title bar. See [desktop checks](tests/Gui/README.md) for required permissions and interactive runs.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid linux-x64 -Suite Integration` with .NET 8, Python 3.12, Clang, Xvfb and xauth. See [Linux CEF OffScreen](docs/linux-offscreen.md) for the display and subprocess configurations.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Integration` on macOS arm64 with .NET 8, Python 3.12 and Xcode command-line tools. The suite builds and runs a CEF `.app` bundle.

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Stability` for 20 cold starts and 100 create/close cycles only. Use `-Suite Integration -Stability` to include them in a local integration run. CI uses `-Suite Integration -ExcludeGui` alongside the separate GUI suite.

## Project Structure

- **contracts/** — Published CefSharp assembly metadata, API contracts, and behavior baselines.
- **docs/** — Project documentation and supported configurations.
- **eng/** — Build and verification infrastructure.
  - **pinvoke/** — Dependency version locks and verification scripts.
- **packaging/** — NuGet package definitions, native assets, and build targets.
  - **Windows/** — Common and control package definitions, Runtime deployment targets and framework marker.
- **src/** — Standalone backend, CefSharp compatibility adapter, and OffScreen host.
  - **Backend.Cef/** — CEF object lifetime, threading, and browser operations.
  - **Backend.Cef.Interop/** — CEF C ABI bindings and native library loading.
  - **Backend.Ipc/** — Messaging between browser and renderer processes.
  - **Backend.Platform/** — Platform-specific startup and message loops.
  - **Backend.Renderer/** — V8 execution and renderer callbacks.
  - **Backend.Subprocess/** — CEF helper executable and startup.
  - **CefSharp.Runtime/** — Maps CefSharp interfaces to the backend and provides `CefSharp.Core.Runtime.dll`.
  - **OffScreen.Portable/** — Cross-platform subset of the CefSharp OffScreen API.
- **tests/** — Verification suites for the backend and its distribution.
  - **Abi/** — Native and managed ABI comparisons.
  - **Contracts/** — CefSharp assembly and API compatibility checks.
    - **BindingProbe/** — Consumer compiled against the official CefSharp facade.
    - **TestRuntime/** — Binding probe implementation.
  - **Gui/** — Desktop host and control tests, review templates and interactive evidence checks.
    - **WindowsControls/** — Official WPF and WinForms controls with both Windows backends.
    - **MacAppKit/** — Test-only AppKit event tracking, manual window drag probe and CoreGraphics mouse driver.
  - **Integration/** — Browser lifecycle and runtime behavior tests.
    - **BrowserLifecycle/** — CPU OffScreen and helper lifecycle fixture for Windows, Linux, and macOS.
    - **CoreSmoke/** — Published consumer of the independent core package.
    - **PortableOffScreenSmoke/** — Linux and macOS consumer of the portable CefSharp OffScreen subset.
    - **SharedOffScreen/** — UI-independent OffScreen scenario compared with the Windows official backend.
  - **Packaging/** — NuGet installation, asset selection, and publish checks.
    - **PackageConsumer/** — WPF package consumer built from the binding probe source.
  - **Switch/** — Checks for swapping to the replacement package and back without consumer source changes.
    - **OfficialFixture/** — Frozen WPF `net462` consumer and its locked NuGet inputs.
    - **WinFormsFixture/** — Frozen WinForms x64 consumer and HWND checks.
    - **OffScreenFixture/** — Frozen OffScreen x64 consumer with central package management.
    - **FrozenPlugin/** — Source of the plugin loaded from frozen bytes by the fixture.
    - **evidence/** — Recorded Windows official baseline and acceptance results.
- **tools/** — CEF binding generation and ABI verification tools.
  - **AbiProbe/** — Native probes for CEF type layouts and calling conventions.
  - **ContractExtractor/** — Reads metadata from locked CefSharp packages without loading their assemblies.
  - **InteropGen/** — Generates interop bindings from CEF headers.

## Development Guidelines

- Follow the repository's `.editorconfig` when modifying or adding files.
- Name files, code identifiers, package metadata and verification records for the component or behavior they describe. Keep implementation milestones in private planning notes.
- Update the Project Structure section of `AGENTS.md` whenever the project layout changes, and keep the document concise.
- Update related documentation and tests alongside code changes so they reflect the current implementation and requirements.
- Keep documentation paragraphs on single source lines, preserving Markdown structure.
- Keep documentation updates concise and readable; integrate necessary information into the relevant sections rather than appending detailed fix histories.

## Git Commit Conventions

- Use Conventional Commits: `<type>(<scope>): <summary>`, with concise English summaries.
- Optional scope: affected project, area, class, or file.
- For non-trivial changes, explain why and how in the body.
- When committing, separate production code and test-related changes.
