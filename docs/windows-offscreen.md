# Windows CEF OffScreen

The independent Windows x64 host and `Backend.Subprocess.exe` use framework-dependent .NET 8 apphosts. Both load the locked CEF install beside the executable and check the API version and hash before entering CEF. The apphost passes its module handle as `HINSTANCE`, and CEF reads the original Windows command line. The shared entry can continue as the browser when CEF returns `-1`. The dedicated helper requires a child role and propagates the CEF child exit code.

The Windows host uses CEF's separate UI thread. It waits for browser-process context initialization before posting browser creation, and dispatches final shutdown back to the initialization thread after `OnBeforeClose` and request draining. The current apphost configuration uses CEF without its sandbox for the loopback fixture. The configuration with the upstream Windows sandbox and bootstrap remains outside this fixture.

In the renderer, creation of a main-frame V8 context sends a versioned CEF process message containing the renderer PID. The browser associates the message with the CEF-supplied browser and frame IDs. Both processes use CEF's built-in schemes. Windowless rendering delivers copied BGRA pixels with the actual stride, dirty rectangles, and view or popup type.
