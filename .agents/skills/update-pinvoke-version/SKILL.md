---
name: update-pinvoke-version
description: Bump the CefSharp.PInvoke product and NuGet package version for a preview, release candidate, stable release, or independent fix on the same upstream CefSharp version.
---

# Update the PInvoke Version

Read `AGENTS.md` and run commands from the repository root. For an upstream upgrade, use [update-cefsharp](../update-cefsharp/SKILL.md) and reset `pinvokeRevision` to 0 when `officialVersion` changes.

1. Run `python -B eng/pinvoke/product_version.py` to check the current version.
2. For an independent release, edit only [versions.lock.json](../../../eng/pinvoke/versions.lock.json). Keep `officialVersion` aligned with upstream CefSharp. Increment `pinvokeRevision` once when starting a new release after a stable one. Keep it fixed through previews, release candidates and the stable release.
3. Set `pinvokePrerelease` to `"preview.N"` or `"rc.N"` starting at 1, or `""` for stable.
4. Rerun the version command, confirm the requested version and run `python -B tests/Packaging/test_candidate.py`.

| Official | Revision | Prerelease | Package | Assembly | File |
| --- | --- | --- | --- | --- | --- |
| 158.0.70 | 0 | preview.1 | 158.0.70-preview.1 | 158.0.70.0 | 158.0.70.0 |
| 158.0.70 | 0 | | 158.0.70 | 158.0.70.0 | 158.0.70.0 |
| 158.0.70 | 2 | rc.1 | 158.0.70.2-rc.1 | 158.0.70.0 | 158.0.70.2 |
| 158.0.70 | 2 | | 158.0.70.2 | 158.0.70.0 | 158.0.70.2 |

[Version.props](../../../eng/pinvoke/Version.props) keeps `AssemblyVersion` at `<officialVersion>.0` and includes the revision in `FileVersion`. The SDK appends the Git commit to the informational version in a Git checkout. Preserve upstream binary metadata.

Keep Core and all eight compatibility packages at the same product version. Windows desktop previews and CI candidates replace the prerelease label with a unique validation suffix.

Use `v<packageVersion>` for release tags. Tag, push or publish only when authorized.
