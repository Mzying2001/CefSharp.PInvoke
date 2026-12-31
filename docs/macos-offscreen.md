# macOS CEF OffScreen

The `osx-arm64` host runs in a macOS `.app` with the locked CEF framework in `Contents/Frameworks`. Each CEF helper role has its own executable and bundle identifier. The bundle builder preserves the framework resources and executable modes and creates the version symlinks used by the locked CEF distribution. Single-file .NET apphosts embed the managed assemblies. Self-contained deployments include the .NET runtime inside the bundle. For multi-file publishes, managed assemblies and runtime configuration files live in `Contents/Resources` with relative links from `Contents/MacOS` so the apphost can locate them without treating them as nested Mach-O code. Relative links beside the entry DLL resolve native imports such as the AppKit bridge independently of the working directory. The fixture signs the native code ad hoc.

Use the [console lifecycle](runtime-binding.md#windowless-console-host) with `MultiThreadedMessageLoop = false` and `ExternalMessagePump = true`. Call `Cef.Initialize`, `Cef.RunMessageLoop` and `Cef.Shutdown` on the AppKit main thread. Schedule `Cef.QuitMessageLoop` on the CEF UI thread when browser work finishes.

The main process creates an `NSApplication` that implements `CefAppProtocol`. A Core Foundation run-loop source wakes the main thread for CEF work and for shutdown. The external message pump coalesces deadlines, guards against reentrant work, and supplies a periodic fallback. CEF UI callbacks and final Shutdown run on the AppKit main thread.

`IFrame.ViewSource()` opens a read-only AppKit window on the main thread. It uses the selected frame’s source as plain text, keeps it in memory and closes any remaining source windows at shutdown.

The helpers use the original Darwin argument vector and resolve the framework relative to their executable. With the sandbox enabled, each applicable helper initializes the distribution's `libcef_sandbox.dylib` before loading the CEF framework and entering `cef_execute_process`. The test suite has separate sandboxed and unsandboxed cases.

## Verification

Run `pwsh ./eng/pinvoke/build.ps1 -Rid osx-arm64 -Configuration Release` to assemble the fixture bundle. Run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Integration` on a [configured macOS arm64 host](build-and-test.md#prerequisites). The native runner accepts `python3 eng/pinvoke/verify_macos_integration.py --stability` to include 20 cold starts and 100 browser cycles. Use `--stability-only` to run just these checks. Run `python3 -B eng/pinvoke/verify_offscreen_host.py` to check the .NET 8 control with the public CefSharp message loop APIs.

Integration checks the renderer helper path and Seatbelt launch, navigation, CPU BGRA at 1× and 2×, popup geometry, decoded DevTools PNG colors and process cleanup. [Packaging](build-and-test-details.md#deployment-checks) verifies the signed console app in four publish modes. Its executables receive build UUIDs derived from their bundle identities and published content before signing. Both fixture apps use direct loopback HTTP.

The source host can monitor a new AppKit print panel with `CEF_PINVOKE_TEST_PRINT_PANEL=1`. A pass requires the Cancel button, panel dismissal and both page print events. The monitoring helper is compiled only into the test host.

### Package deployment

The preview covers four publish modes with ad hoc signatures. Automated runs use `--use-mock-keychain` with disposable profiles to avoid interactive access prompts between builds. Only the test runner sets this flag. The candidate check matches each manifest to a successful sandboxed run with a Seatbelt renderer and clean shutdown. Distribution signing and real Keychain access across upgrades remain unverified and are outside preview acceptance.

The single-file integration hosts keep the unmodified CefSharp.Core.dll in Contents/Resources with a relative link in Contents/MacOS. Its module initializer needs a file-backed assembly location. The runner verifies the signed bundle and checks the deployed bytes against the locked Common implementation before launch.

The packaged consumer records its renderer path, repeated navigation, PNG and clip results, and shutdown.

### Lifecycle and GUI checks

The lifecycle test records CEF work during a nested AppKit modal run-loop mode and an idle interval. Results are written under `artifacts/osx-arm64/integration/<run>/`. The lifecycle bundle also checks the AppKit event tracking mode. Use the [AppKit drag checks](../tests/Gui/README.md#automated-macos-drag) in a logged-in GUI session to verify that the renderer responds while the window moves. CI uses `--exclude-gui` for basic integration and runs the AppKit cases in GUI Tests. Manual and scheduled CI runs enable `-AutomatedDrag` there. Use `-Suite Gui -Interactive` for a physical drag.
