# CEF ABI verification

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Abi` on a matching host. Supported RID inputs are `win-x64`, `linux-x64` and `osx-arm64`. Install Python 3.12, Clang and the platform SDK, and the .NET 8 SDK or a newer SDK with the .NET 8 runtime. Windows also builds and runs the .NET Framework 4.6.2 probe.

The verifier caches the locked distribution under `artifacts/cef-cache` and can reuse archives already downloaded to `artifacts/p0/downloads`. It checks the archive before extraction and validates the version header digests before each generation. The `generation.json` output records the full header set, Clang command and version.

The ABI suite regenerates bindings twice, compiles a C probe from the selected distribution headers, and compares each emitted size, alignment, field offset and enum value with the managed result. A separate library checks calls in both directions with a function table, self pointer, pointer argument and signed return. Find the report in `artifacts/<rid>/abi.json`.

The load probe opens the locked distribution through a Unicode directory name and checks `cef_api_hash`, the selected API version, and the CEF commit before exposing any bound functions. Windows loads dependencies from the DLL directory and system defaults. Linux loads by absolute path and uses the distribution's ELF dependency search rules. The macOS framework exports `cef_api_hash`, `cef_api_version` and `cef_initialize`. Its supplied wrapper implements `cef_load_library` using `dlopen` with lazy, local, first-image resolution. The loader uses the same flags and provides the wrapper's relative main and helper path resolution.

Input string storage is pinned for the native call. Output strings copy by UTF-16 length and clear the CEF-allocated buffer. Userfree results transfer the struct and buffer to the caller and require the userfree release function. Lists, maps and multimaps each own their corresponding allocation, borrow append arguments through the call, and return output strings that the caller clears.

Browser and frame table results transfer a reference. The lifecycle and paint callbacks also consume the browser reference passed by the CEF C API, as shown by the matching CEF wrapper's `refptr_diff` handling. Callback `self` stays valid through the call, and an additional reference protects the managed root while the callback runs. Frame operations check native validity separately from reference ownership. Paint handlers copy the BGRA buffer and dirty rectangles before passing data to other code.

The lifecycle fixture checks double disposal, invalid frames, compacting GC, release during native callbacks, invalid paint data, handler exceptions and task completion. The shutdown test waits for the last close callback before releasing roots and invokes shutdown on the owner thread. Its dispatcher controls the order independently of a desktop host.
