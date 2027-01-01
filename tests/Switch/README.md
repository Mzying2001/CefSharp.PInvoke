# Windows desktop fixtures

## Package round trips

Set up [`$source`](../../docs/build-and-test-details.md#package-verification) in the same PowerShell session and run `& ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Switch @source`. Each host restores and publishes the locked official packages, the matching PInvoke entry and then the original locked packages in three isolated directories. The replacement phase also requires an explicit matching Native package. Use win-x86 under WOW64 or win-arm64 on native ARM64 for the other Windows targets. Only win-x64 uses the archived plugin binary. The other targets rebuild the plugin from pinned sources once and reuse it across all three phases. The verifier compares application sources, BAML generation, plugin bytes, restore graphs, actual modules, browser behavior and process shutdown. Inspect `artifacts/<rid>/switch/<run>/switch-report.json`. Use `-Control Wpf`, `-Control WinForms` or `-Control OffScreen` to isolate a failure.

## Official baselines

Windows test hosts disable `AutofillAiWalletPrivatePasses` and `AutofillAmbientAutofill` for both providers to avoid [Windows password probes on fresh profiles](https://issues.chromium.org/issues/541310282). Keep each profile isolated. When evaluating removal, use a dedicated Windows test account in a VM and check Security events 4625 and 4740 after each launch. Stop on the first related authentication failure.

Run from the repository root on an interactive Windows x64 desktop with the [pinned SDK and desktop runtime](../../docs/build-and-test.md#prerequisites). The official runs use only CefSharp 158.0.70 .NETCore packages and their CEF 158.0.7 dependencies. The WindowsControls suite reuses each published host in an isolated replacement directory with the managed helper. It records browser and process reports and loaded file hashes under the comparison directory. Package switching and rollback require separate verification.

| Host | Direct references | Host-specific checks |
| --- | --- | --- |
| Wpf | Common and Wpf | Dispatcher, BAML, XAML lookup and first colored paint |
| WinForms | WinForms | Native child HWND and resize |
| OffScreen | OffScreen via central versions | CPU Bitmap and DevTools PNG |

```powershell
pwsh ./eng/pinvoke/verify-inputs.ps1 -ArchiveRoot artifacts/official-inputs
$root = Join-Path $PWD "artifacts/official-baseline/$([guid]::NewGuid())"
foreach ($i in 1, 2) {
    pwsh ./eng/pinvoke/run-official.ps1 -Mode Smoke -OutputRoot $root -NuGetSource "$PWD/artifacts/official-inputs"
    if ($LASTEXITCODE) { throw "Official run $i failed" }
}
$runs = @(Get-ChildItem $root -Directory)
python -B tests/Switch/official.py compare $runs[0].FullName $runs[1].FullName
python -B tests/Switch/test_report.py
```

Omit `-NuGetSource` to restore from NuGet.org. Use `-Control Wpf`, `-Control WinForms` or `-Control OffScreen` for diagnosis. Each host gets its own unused package cache, source copy, publish directory, process and profile. The [fixture lock](fixture.lock.json) and [host lock](hosts.lock.json) cover source, XAML, resources, lock files and the separately compiled [plugin](OfficialFixture/plugins/FrozenPlugin.dll). Keep plugin bytes fixed across deployments.

### Reading the report

The [two recorded runs](evidence/win-x64/acceptance.json) cover loaded modules, helper and renderer observations, ordered events, JavaScript value and exception, PNG dimensions and center color, and clean shutdown. These historical smoke results predate the Autofill switches. The deployment manifests are regenerated separately from the current locked sources and record the dependency graph and package member hashes. The comparison uses decoded pixels. PNG byte hashes and timings are diagnostic. Each fresh run writes `deployment.json`, `environment.json` and a `smoke` directory under the host name.

### WPF

Run `pwsh ./eng/pinvoke/run-official.ps1 -Mode Measure` to capture a standalone official run. The WPF fixture finishes the initial blank navigation before loading the local page and waits for the main frame V8 context before evaluating scripts. First paint timing starts at browser construction.

Each measurement starts 20 cold processes and creates and closes 100 browsers in a single additional process. Exclude the first 10 iterations from warm statistics. Use nearest-rank P95 for paint, least-squares slope for RSS and cumulative application process counters for CPU and managed allocations. Force GC before counting live wrappers. The [sampling profile](evidence/win-x64/performance-profile.json) defines the run sizes. Keep the [historical official runs](evidence/win-x64/official-series.json) for context. Run `python -B tests/Switch/test_performance.py` to replay the primary baseline and test the comparison rules.

Each WPF pair uses its own official measurements. The JSON report includes both sets of values, the replacement minus official delta and the percentage change relative to official. A zero denominator or a nonpositive RSS slope on either side produces a null percentage. The three-pair report compares the means of the individual metrics, including the mean of the three P95 values. The console and GitHub Actions summary show the same comparisons. Performance differences never fail a run. Incomplete evidence, mismatched environments within a pair and unclean shutdowns still fail verification.

### Business application

Run `python -B tests/Switch/verify_business.py ../MonkeySharp --source-only` to verify the pinned commit and Git tree without modifying the external checkout. For an end-to-end check on Windows, run `python -B tests/Switch/verify_business.py ../MonkeySharp artifacts/candidate/feed artifacts/business` at the candidate commit. Use a fresh output directory. Pass `--source <directory>` for an offline NuGet source containing official and application dependencies. The verifier exports the pinned Demo, adapts its projects and JavaScript registration to .NET 8, and freezes the resulting business inputs. It runs the full smoke suite with official .NETCore packages, the candidate packages and then the official packages again, each in a separate directory. Keep `business.json` and the three smoke reports alongside the independent desktop fixture results.

### Combined verification

The CI `officialOnly` input selects the [official contract and desktop checks](../../docs/build-and-test-details.md#official-baselines-and-contracts). The three Common reports must use the same commit. Production package switching and cross-platform browser behavior are outside this baseline.
