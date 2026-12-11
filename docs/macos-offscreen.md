# macOS CEF OffScreen

The `osx-arm64` host runs in a macOS `.app` with the locked CEF framework in `Contents/Frameworks`. Each CEF helper role has its own executable and bundle identifier. The bundle builder preserves the framework resources and executable modes and creates the version symlinks used by the locked CEF distribution. Self-contained .NET apphosts embed the managed assemblies and keep the native runtime libraries inside the bundle. The fixture signs the native code ad hoc.

The main process creates an `NSApplication` that implements `CefAppProtocol`. A Core Foundation run-loop source wakes the main thread for CEF work and for shutdown. The external message pump coalesces deadlines, guards against reentrant work, and supplies a periodic fallback. CEF UI callbacks and final Shutdown run on the AppKit main thread.

The helpers use the original Darwin argument vector and resolve the framework relative to their executable. With the sandbox enabled, each applicable helper initializes the distribution's `libcef_sandbox.dylib` before loading the CEF framework and entering `cef_execute_process`. The test suite has separate sandboxed and unsandboxed cases.

## Verification

Run `pwsh ./eng/pinvoke/build.ps1 -Rid osx-arm64 -Configuration Release` to assemble the fixture bundle. Run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Integration` on macOS arm64 with .NET 8, Python 3.12 and the Xcode command-line tools. The native runner accepts `python3 eng/pinvoke/verify_macos_integration.py --stability` for 20 cold starts and 100 browser cycles. Use `python3 eng/pinvoke/verify_macos_integration.py --portable-app` for the separately published consumer of [CefSharp.OffScreen.Portable](../src/OffScreen.Portable/OffScreen.Portable.csproj).

The suite checks the real renderer helper path and Seatbelt launch, navigation, CPU BGRA at 1× and 2×, popup geometry, decoded DevTools PNG colors, the portable consumer and process cleanup. A separate CI runner assembles and verifies the signed portable app. Its executables receive build UUIDs derived from their bundle identities and published content before signing. Both fixture apps use direct loopback HTTP. The portable probe records its renderer path, repeated navigation, PNG and clip results, and shutdown. The lifecycle test records CEF work during a nested AppKit modal run-loop mode and an idle interval. Results are written under `artifacts/osx-arm64/integration/<run>/`. Real desktop dragging and IME input require a logged-in desktop and suitable runner permissions.
