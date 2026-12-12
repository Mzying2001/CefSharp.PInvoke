# AGENTS.md

## Project Overview

CefSharp.PInvoke is a standalone CEF P/Invoke backend with a compatibility layer for existing CefSharp applications.

## Build and Test

See [Build and test](docs/build-and-test.md) for prerequisites, build and packaging commands, and verification suites.

Run the scripts under `eng/pinvoke/` from the repository root on a host matching the target RID. Run the suites relevant to your changes and report any checks you could not run.

## Project Structure

- **contracts/** — Published CefSharp assembly metadata, API contracts, and behavior baselines.
- **docs/** — Build and test instructions, supported configurations, and verification details.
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
