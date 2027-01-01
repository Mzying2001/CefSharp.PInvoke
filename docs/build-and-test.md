# Build and test

Run the commands from the repository root in PowerShell 7. [Build](#build) for the current host, then [choose a test suite](#test) or [pack locally](#pack).

## Architecture validation

[Candidate verification](https://github.com/Mzying2001/CefSharp.PInvoke/actions/runs/53119317724) passed on all six RIDs, including `win-x86` under WOW64 and native `win-arm64` and `linux-arm64`. [Interactive desktop review](../tests/Gui/README.md#interactive-review) remains separate.

For WOW64 use x64 PowerShell, Python and SDK with the MSVC x86 tools, win-x86 host pack and x86 .NET and WindowsDesktop runtimes 8.0.34. Pass `-Rid win-x86` to build and verify and `--rid win-x86` to the OffScreen probe.

## Prerequisites

Install an SDK that targets .NET 8, the .NET 8 runtime, Python 3.12, Clang and the platform SDK.

To match [CI](../.github/global.json), install SDK 8.0.428 with runtime 8.0.34 and run `Copy-Item .github/global.json ./global.json` in a clean checkout. Remove the root copy afterwards.

| RID | Additional requirements |
| --- | --- |
| [`win-x64`](windows-offscreen.md) | Windows SDK, Visual C++ x64 build tools, an x64 .NET SDK and Microsoft.WindowsDesktop.App 8.0.34. Windows bootstrap builds need the win-x64 host pack 8.0.34. Sign in to a desktop session for GUI, control and package switching tests. |
| [`win-x86`](windows-offscreen.md) | Use the WOW64 prerequisites above and sign in to a desktop session. |
| [`win-arm64`](windows-offscreen.md) | Native ARM64 Windows, Windows SDK, Visual C++ ARM64 tools, ARM64 .NET SDK, host pack and Windows Desktop runtime. Use a desktop session for GUI checks. |
| [`linux-x64` and `linux-arm64`](linux-offscreen.md) | Install binutils and the shared libraries required by CEF as listed in the [Linux CI job](../.github/workflows/ci.yml) and use Xvfb and xauth for browser tests. Sandboxed runs require a non-root session with [user namespaces and seccomp](linux-offscreen.md#console-browser). |
| [`osx-arm64`](macos-offscreen.md) | Install the Xcode command-line tools. See [desktop checks](../tests/Gui/README.md) for mouse permissions and interactive runs. |

```powershell
dotnet --version
dotnet --list-runtimes
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier # Set 'win-x86' explicitly for WOW64.
$python = if ($IsWindows) { 'python' } else { 'python3' }
```

## Build

Build in Release to run the [OffScreen console probe](build-and-test-details.md#verification-reports). Both `Debug` and `Release` write [outputs](build-and-test-details.md#build-inputs-and-outputs) to `artifacts/runtime/<rid>/<configuration>/`.

```powershell
pwsh ./eng/pinvoke/build.ps1 -Rid $rid -Configuration Release
& $python -B eng/pinvoke/verify_offscreen_host.py --rid $rid
```

### Visual Studio

On Windows, run `.\open-vs.bat -Rid $rid` to open the solution in Visual Studio 2022 17.14 or later.

### Run the browser demos

Select `WinFormsDemo` or `WpfDemo` as the startup project and press **F5** in Debug. See [demo package options](build-and-test-details.md#demo-packages) and [demo checks](../tests/Gui/README.md#demo-applications).

To build the demos from the command line on Windows:

```powershell
pwsh ./eng/pinvoke/prepare-demo-packages.ps1 -Rid $rid -Refresh
dotnet build demos/WinForms -p:RuntimeIdentifier=$rid
dotnet build demos/Wpf -p:RuntimeIdentifier=$rid
```

## Test

Replace `Abi` with a suite below. For `Packaging` and `Switch`, follow [package verification](build-and-test-details.md#package-verification) to supply the candidate feed.

```powershell
pwsh ./eng/pinvoke/verify.ps1 -Rid $rid -Suite Abi
```

### Verification suites

| Suite | Hosts | What it checks |
| --- | --- | --- |
| `Abi` | All | [Generated bindings, native layouts, calling conventions and core package](cef-abi.md) |
| `Integration` | All | Browser lifecycle, renderer and OffScreen behavior on [Windows](windows-offscreen.md#verification), [Linux](linux-offscreen.md#verification) and [macOS](macos-offscreen.md#verification) |
| `Gui` | All | [Windows controls, Linux Xvfb rendering and macOS AppKit behavior](../tests/Gui/README.md) |
| `Stability` | All | 20 cold starts and 100 create/close cycles, optionally with [stress and performance measurements](build-and-test-details.md#performance-measurements) |
| `Contracts` | All | [Runtime binding and reference resolution](runtime-binding.md#facade-binding) |
| `Packaging` | All | [NuGet assets, published consumers and loaded modules](build-and-test-details.md#deployment-checks) |
| `WindowsControls` | Windows | [Official and replacement WPF, WinForms and shared OffScreen behavior](runtime-binding.md#acceptance) |
| `Switch` | Windows | [WPF, WinForms and OffScreen package round trips](../tests/Switch/README.md) |

On Windows, `Gui` and `WindowsControls` run the same automated checks. Choose `Gui` for interactive review.

See [suite options](build-and-test-details.md#verification-options) for interactive runs, CI flags and stress tests, or [API behavior evidence](build-and-test-details.md#api-behavior-evidence) to reproduce coverage reports.

## Pack

To change the package version, follow [Update the PInvoke Version](../.agents/skills/update-pinvoke-version/SKILL.md).

### Local packages

```powershell
# Independent core on any supported host
pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -Configuration Release -Core

# Windows desktop preview only
if ($IsWindows) { pwsh ./eng/pinvoke/pack.ps1 -Rid $rid -OutputRoot "artifacts/$rid/desktop-preview" }
```

To verify the cross-platform control, [assemble the eleven-package candidate feed](build-and-test-details.md#cross-platform-candidate) or [use a CI feed](build-and-test-details.md#package-verification). The Windows preview contains only six packages.

For release checks, see [candidate verification](build-and-test-details.md#candidate-verification) and [official inputs and contracts](build-and-test-details.md#official-baselines-and-contracts).
