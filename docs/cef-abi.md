# CEF ABI verification

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Abi` on a matching host. Supported RID inputs are `win-x64`, `linux-x64` and `osx-arm64`. Install Python 3.12, Clang and the platform SDK, and the .NET 8 SDK or a newer SDK with the .NET 8 runtime. Windows also builds and runs the .NET Framework 4.6.2 probe.

The verifier caches the locked distribution under `artifacts/cef-cache` and can reuse archives already downloaded to `artifacts/p0/downloads`. It checks the archive before extraction and validates the version header digests before each generation. The `generation.json` output records the full header set, Clang command and version.

The ABI suite regenerates bindings twice, compiles a C probe from the selected distribution headers, and compares each emitted size, alignment, field offset and enum value with the managed result. A separate library checks calls in both directions with a function table, self pointer, pointer argument and signed return. Find the report in `artifacts/<rid>/abi.json`.
