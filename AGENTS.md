# AGENTS.md

## Project Overview

CefSharp.PInvoke is a standalone CEF P/Invoke backend with a compatibility layer for existing CefSharp applications.

## Build and Test

See [Build and test](docs/build-and-test.md) for prerequisites, build and packaging commands, and verification suites.

Run the scripts under `eng/pinvoke/` from the repository root on a host matching the target RID. Run the suites relevant to your changes and report any checks you could not run.

## Project Structure

- **assets/** — Shared project assets.
- **contracts/** — Versioned CefSharp API contracts, assembly metadata, and behavior baselines.
- **demos/** — WinForms and WPF browsers that consume the Windows P/Invoke packages.
- **docs/** — Project documentation.
- **eng/** — Build and verification infrastructure.
  - **pinvoke/** — Dependency locks, shared product version settings, and scripts for building, packaging, and verification.
- **packaging/** — NuGet packaging.
  - **PackageGuard/** — Build and publish checks for conflicting NuGet providers.
  - **Native/** — Linux and macOS CEF payloads, deployment targets and app bundle signing.
  - **Windows/** — Windows facade and Native package definitions, CEF bootstrap and deployment targets.
    - **Launcher/** — Build tool for applying application version and icon resources to Windows sandbox launchers.
- **src/** — Backend and CefSharp compatibility layer.
  - **Backend.Cef/** — CEF object lifetime, threading, and browser operations.
  - **Backend.Cef.Interop/** — CEF C ABI bindings and native library loading.
  - **Backend.Ipc/** — Message types shared by browser and renderer processes.
  - **Backend.Platform/** — Platform startup, browser sessions, and message loops.
  - **Backend.Renderer/** — Renderer callbacks, V8 execution, JavaScript bindings and sandboxed native child support.
  - **Backend.SelfHost/** — Windows SelfHost bridge to the P/Invoke subprocess entry point.
  - **Backend.Subprocess/** — CEF helper executable.
  - **CefSharp.PInvoke.Hosting/** — Main-thread initialization, application dispatch and shutdown for OffScreen hosts.
  - **CefSharp.Runtime/** — Replacement `CefSharp.Core.Runtime.dll` that maps CefSharp APIs to the backend.
  - **CefSharp.OffScreen/** — Signed .NET 8 OffScreen control built from the locked CefSharp sources.
- **tests/** — Test suites, fixtures, and verification records.
  - **Abi/** — Managed ABI and object lifetime checks.
  - **Contracts/** — Runtime binding probes and CefSharp API coverage checks.
  - **Gui/** — Desktop control tests and interactive review tools.
  - **Integration/** — Browser lifecycle, OffScreen scenarios, and package smoke tests.
  - **Packaging/** — NuGet restore, asset selection, publish, and load checks.
  - **Switch/** — Same-version package switching, candidate verification and frozen consumer checks.
- **tools/** — Code generation and verification tools.
  - **AbiProbe/** — Native CEF probes and ABI comparisons.
  - **ContractExtractor/** — API contract extraction from CefSharp assembly metadata.
  - **InteropGen/** — CEF binding generation from C headers.

## Development Guidelines

- Follow the repository's `.editorconfig` when modifying or adding files.
- Name files, code identifiers, package metadata and verification records for the component or behavior they describe. Keep implementation milestones in private planning notes.
- Update the Project Structure section of `AGENTS.md` whenever the project layout changes, and keep the document concise.
- Update related documentation and tests alongside code changes so they reflect the current implementation and requirements.
- Keep documentation paragraphs on single source lines, preserving Markdown structure.
- Keep documentation updates concise and readable; integrate necessary information into the relevant sections rather than appending detailed fix histories.
- After completing a task, move unneeded caches and generated files in `artifacts/` to the Recycle Bin or Trash.

## Git Commit Conventions

- Use Conventional Commits: `<type>(<scope>): <summary>`, with concise English summaries.
- Optional scope: affected project, area, class, or file.
- For non-trivial changes, explain why and how in the body.
- When committing, separate production code and test-related changes.
