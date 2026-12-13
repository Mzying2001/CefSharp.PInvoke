# Windows package switching

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Switch` with the [Windows build prerequisites](../../docs/build-and-test.md#prerequisites), the x64 .NET 8 runtime and a logged-in desktop. Add `-Control Wpf`, `-Control WinForms` or `-Control OffScreen` for a single host. The runner builds a local feed, verifies the frozen inputs and publishes three independent copies of each consumer under `artifacts/win-x64/switch/<run>/`. A local run with all three hosts retained about 23 GiB of isolated package caches, build outputs and CEF installations.

The official and restored stages use the original project and locked graph. Only the replacement copy changes the entry references and matching central versions before resolving a new lock file. Each stage launches the published executable with a fresh browser profile, checks the default helper and renderer, and waits for a clean exit. The WPF consumer references both Common and Wpf. Each other consumer directly references its control package.

### Business application

After packing Windows Release, run `python -B tests/Switch/verify_business.py ../MonkeySharp <pack-output>/feed <fresh-output>` on a Windows desktop. The script exports the pinned Git commit to three isolated directories, changes only the replacement project references and runs the complete Demo smoke case with a fresh profile in each. It checks Runtime hashes, source digests, every reported assertion, process exit and the restored dependency graph. Keep `business.json` and the three smoke reports.

### Reading the report

The runner writes `switch-report.json` even if a phase fails. A successful report includes exact project and central-version diffs, frozen input hashes, the restore graph, the package member and SHA256 of each deployed DLL, loaded assemblies and modules, browser observations and helper PIDs. The WPF case checks compiled BAML and the XAML type lookup inside the running application. Screenshots compare decoded dimensions and the center pixel. Encoded PNG hashes and timings are diagnostic.

The report compares event order, defaults, versions, script results and exceptions against the official run. Paths are checked against each backend's layout. The restored package files must match the official files byte for byte. CI runs one job per host and archives the report, lock files, restore graphs and diagnostics. Run `python -B tests/Switch/test_report.py` to check rejection of unrelated edits, changed plugin bytes, behavior differences and rollback contamination.

### Combined verification

The `shared-comparison` workflow artifact contains `shared-comparison.json` for the four OffScreen runs and `host-verification.json` for the Windows round trips and automated GUI checks. The latter requires the same checkout commit in every report, records the frozen plugin digest per host and keeps [interactive review](../Gui/README.md) pending. On a pull request the checkout commit is the test merge commit. Manual and scheduled CI runs also verify the macOS drag and recalculate all three `stability-<rid>` performance reports from their journals and process records. To replay the full check, extract the GUI, Switch, stability and shared OffScreen artifacts by name into one directory, copy `shared-comparison.json` to its root and run `python -B tests/Switch/host_verification.py <directory> <commit> --require-drag --require-performance`. Use `--require-stability` for archived lifecycle-only runs.

## Official baselines

The WinForms and OffScreen fixtures use the WPF fixture's HTML and frozen plugin. Both verify the main-frame request, JavaScript value and exception, PNG dimensions and color, and browser shutdown. WinForms checks the child HWND before and after resizing. OffScreen checks the CPU Bitmap and uses central package management. The additional input hashes are in `hosts.lock.json`. Publish either project with `dotnet publish tests/Switch/WinFormsFixture -c Release -p:Platform=x64 -p:RestoreLockedMode=true` (substitute `OffScreenFixture` for OffScreen). Run its executable with an absolute empty evidence directory as the sole argument.

### WPF

The `OfficialFixture` mirrors MonkeySharp Demo's WPF host, `net462` target, x64 process, CEF subdirectory and dispatcher-owned initialization and shutdown. It exercises a repository-owned local page and a small separately compiled plugin. `fixture.lock.json` records the fixture inputs, plugin SHA256, official assembly identities and default helper. `OfficialFixture/packages.lock.json` records the exact NuGet graph selected for this fixture. The original Demo restore graph is in `eng/pinvoke/versions.lock.json`.

Build on Windows x64 with the .NET 8 SDK, .NET Framework 4.6.2 Developer Pack, .NET Framework 4.x runtime and an interactive desktop. For a direct fixture run, restore with `dotnet restore tests/Switch/OfficialFixture --locked-mode -p:Platform=x64`, then build with `dotnet build tests/Switch/OfficialFixture --no-restore -c Release -p:Platform=x64`. Launch the resulting `OfficialFixture.exe` with an absolute empty evidence directory and the number of browser iterations as arguments. Exit code zero requires runtime navigation, colored OSR paint, JavaScript and its exception response, a correctly sized PNG, and all browser instances closed before shutdown.

The tracked `OfficialFixture/plugins/FrozenPlugin.dll` is the fixture plugin used for all runs. `FrozenPlugin` contains its source and can be built separately for an intentional fixture revision. The baseline uses a freshly built consumer and preserves the plugin bytes for subsequent switch tests.

Run `pwsh ./eng/pinvoke/run-official.ps1 -Mode Measure` for 20 fresh app processes followed by 100 browser lifetimes in one process. Each measured process uses its own cache and writes its evidence under `artifacts/official-baseline/`. The checked-in measurements record the official run. Compare the same machine and desktop mode against `evidence/win-x64/performance-thresholds.json`. Cold first paint starts at browser construction. The in-process run excludes its first 10 iterations from warm aggregates and uses least-squares RSS slope across the remaining 90 samples. CPU, RSS and managed allocated bytes are from the application process.

The WPF fixture waits for the initial `about:blank` load to finish before calling `LoadUrlAsync`. This prevents the blank page from completing the local navigation task. The original official measurements predate this synchronization. All three consumers wait up to ten seconds for the main frame V8 context before the first script. This check runs after WPF records navigation and first paint. The clock still starts at browser construction and the limits are unchanged.

The paired measurement uses the same WPF input and the two deployments from a verified package round trip. Each backend runs the fixed cold and repeated workloads in fresh profiles. The report compares OS build, CPU, physical memory, graphics drivers and resolution, .NET Framework release, native CEF digest and DPI against the recorded machine. Only a matching desktop enforces the absolute performance limits on the replacement. Other desktops still report both sets of metrics and their differences. A changed desktop between phases or an unclean shutdown invalidates the run.

Run `pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke` for the official Windows WPF smoke test. The runner verifies the input hashes, builds into a fresh deployment, checks which assets are actually loaded and records the renderer and helper exit state. Set `-PackageRoot` to a fresh directory to exercise package extraction. [The archived results](evidence/win-x64/acceptance.json) cover two independent deployments, one with a fresh package cache.
