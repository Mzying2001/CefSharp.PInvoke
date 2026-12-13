# Windows CEF OffScreen

The independent Windows x64 host and `Backend.Subprocess.exe` use framework-dependent .NET 8 apphosts. Both load the locked CEF install beside the executable and check the API version and hash before entering CEF. The apphost passes its module handle as `HINSTANCE`, and CEF reads the original Windows command line. The shared entry can continue as the browser when CEF returns `-1`. The dedicated helper requires a child role and propagates the CEF child exit code.

The Windows host uses CEF's separate UI thread. It waits for browser-process context initialization before posting browser creation, and dispatches final shutdown back to the initialization thread after `OnBeforeClose` and request draining. The current apphost configuration uses CEF without its sandbox for the loopback fixture. Release NuGet consumers use the distribution bootstrap, a native child renderer and the existing .NET Framework application. The package installs these files automatically. Launch the original executable name and keep its managed payload and sidecar together.

In the renderer, creation of a main-frame V8 context sends a versioned CEF process message containing the renderer PID. The browser associates the message with the CEF-supplied browser and frame IDs. Configured custom schemes use the same options in the browser and child processes. The lifecycle fixture retains copied BGRA pixels, stride, dirty rectangles and view or popup type. The Windows control adapter delivers the native pixels synchronously during the [paint callback](cef-abi.md).

## Verification

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Integration` on Windows x64 with the .NET 8 SDK and Desktop runtime, Clang, the Windows SDK, and Python 3.12. The fixture publishes the apphosts and locked CEF files to a directory containing spaces and Chinese characters. A loopback HTTP server supplies the same two-color page to both launch modes. The fixture checks the first matching 320 × 240 BGRA frame, the renderer executable and PID, owner and CEF UI threads, the final close callback, and callback roots after shutdown. Separate cases exercise missing helper and protocol mismatch diagnostics.

Add `-Stability` to include 20 cold starts and 100 same-process browser cycles. Use `-Suite Stability` to run just these checks. The Windows controls run separately in GUI Tests. The custom scheme case serves an in-memory page that paints the expected colors after the renderer recognizes its secure origin.

Each run writes `integration.trx`, `processes.json`, a PNG captured through DevTools, and CEF, HTTP, and apphost logs under `artifacts/win-x64/integration/<run>/`. A failure records the process tree before terminating any remaining test processes. The Windows CI job uploads these reports. See [Runtime binding](runtime-binding.md) for the official WPF control fixture.
