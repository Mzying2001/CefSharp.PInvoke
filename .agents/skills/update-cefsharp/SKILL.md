---
name: update-cefsharp
description: Upgrade CefSharp and its matching CEF backend in CefSharp.PInvoke. Use for version updates and compatibility checks.
---

# Update CefSharp

Read `AGENTS.md` and `docs/build-and-test.md` from the repository root.

1. **Pin the release.** Preserve the last verified commit. Check the official NuGet dependencies for the exact CEF version and confirm availability for each supported RID. Refresh `eng/pinvoke/versions.lock.json` with the upstream commit, restore graph, package and asset hashes, distribution metadata, header digests, and platform API hashes.
2. **If CEF changes**, regenerate bindings on matching native hosts. Review layouts, callbacks, ownership, process startup, and resources before updating binding digests. Change the helper protocol only when IPC compatibility changes.
3. **If CefSharp changes**, extract a versioned contract profile. Run `eng/pinvoke/compare_versions.py` against the previous verified commit. Review API differences, adapt Runtime mappings, and capture official behavior baselines. Reset `pinvokeRevision` to 0 and set `pinvokePrerelease` for the [product version](../../../docs/build-and-test.md#product-version). Verify the derived assembly identity and package versions. Update fixture references, NuGet locks, and frozen plugin hashes.
4. **Verify the combination.** When both change, commit and test the native layer first. Run applicable ABI, Contracts, Integration, Packaging, GUI, Switch, and Stability suites. Verify real consumers without changing application source or relaxing thresholds.
5. **Record results.** Update support documentation, release notes, and evidence. Identify unverified combinations. Keep the active profile and reproducible evidence.

Verify one candidate with `eng/pinvoke/verify_upgrade.py`. Switch each Windows host from official packages to the candidate and back to the same official version using isolated caches and profiles.

Push, merge, or publish only when authorized.
