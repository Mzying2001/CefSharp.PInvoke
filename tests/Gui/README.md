# Desktop checks

## Demo applications

[Prepare the demo packages](../../docs/build-and-test.md#run-the-browser-demos). Start each project in Debug under the Visual Studio debugger and confirm that it reaches the local home page. Each demo has its own profile. For both Debug and Release, follow the [interactive checklist](#interactive-review).

For local package debugging, run `.\open-vs.bat -DemoPackageConfiguration Release`, close the solution, then run `.\open-vs.bat` with no refresh flag. With Just My Code enabled, start WpfDemo in Debug and verify that Visual Studio shows no Release warning for `CefSharp.Core.Runtime.dll`. In the Modules window, check that its symbols are loaded and optimization is disabled.

Run `pwsh ./tests/Gui/verify-demos.ps1 -Rid $rid -PackageFeed $feed -PackageManifest $manifest` to build both demos in Debug and Release and test relaunch and shutdown for both configurations and published output.

Run `pwsh ./tests/Gui/verify-demo-relaunch.ps1 -Executable <path-to-demo.exe> -Iterations 3` for each Windows demo in Debug and Release. The script uses a fresh `CEF_PINVOKE_DEMO_PROFILE_ROOT` per iteration, checks that a second launch exits while the original window remains open and closes the first instance immediately. Both processes must exit with code zero. The script removes its temporary profile after each iteration. Normal interactive runs use the existing per-demo profile.

## Automated checks

Use `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Gui` on a matching host with the [integration prerequisites](../../docs/build-and-test.md#prerequisites). The [CI workflow](../../.github/workflows/ci.yml) calls [GUI Tests](../../.github/workflows/gui.yml) on all three platforms and collects `gui-<rid>` artifacts. Manual and scheduled CI runs also require the automated macOS drag and [Stability Tests](../../.github/workflows/stability.yml). Scheduling applies on the default branch. Interactive checks run separately on a logged-in desktop.

| RID | Automatic checks | Evidence under `artifacts/<rid>/` |
| --- | --- | --- |
| win-x64, win-x86, win-arm64 | Official and replacement WPF template properties, zoom commands, HwndHost, CPU paint at two sizes, editor hover cursor, both key overloads, composition updates and callback bounds, WinForms deferred creation, event removal, HWND recreation, resize, PNG, shortcut interception, zoom reset, key input and disposal | `controls/<run>/results/gui.json`, `contracts.json` and PNGs in both result directories |
| linux-x64, linux-arm64 | X11 via Xvfb, 1× and 2× OSR, scaled popup bounds and dismissal | `integration/<run>/gui.json` and per-case PNGs |
| osx-arm64 | Signed lifecycle app, scaled OSR and popup, AppKit modal and event tracking loops | `integration/<run>/gui.json` and per-case PNGs |

On WOW64 the two controls fixtures can share the Windows print bridge. The verifier records the system `%windir%\splwow64.exe` process separately in `windows-print-bridge.json` and requires all browser helpers to exit.

The Windows GUI job covers the managed subprocess. Automatic direct runs also replay the three frozen application hosts with the replacement Runtime and record per-host evidence under the controls run directory. The WPF Switch job also runs the complete comparison on the three Release packages together. Run `pwsh ./eng/pinvoke/verify-windows-controls.ps1 -Rid $rid -PackageFeed <feed> -PackageManifest <package-contract.json>` to reproduce it. The packaged renderer must use the application executable. The `switch-<rid>-Wpf` artifact includes both processes' reports and the comparison under `controls/`.

Check solid interiors and the split at half width against exact RGB `db3412` and `2468bc`. Compare popup dimensions to the view coordinates multiplied by the scale. Exclude text glyphs and their antialiased edges from color comparison. During visual review allow smoothing differences within the same text bounds, and reject clipped or displaced text. A WebGL renderer string and a GPU process are diagnostics. WPF uses CPU OSR.

The Windows fixture starts a second process with the same `RootCachePath` for synchronous and asynchronous initialization. The `relaunch` entry in each `browser.json` records the checks for early exit, callback arguments, working directory and CEF UI thread delivery.

The Windows controls suite opens browser popups with `window.open()` and a link using `target="_blank"`. It checks that the main page retains its browser and address, resizes without resizing the popup, receives clicks while both popups are open and remains usable after each closes. With the P/Invoke WPF control, both native popups must own their context menus and dismiss them on an outside click.

After Windows browser shutdown the harness allows remaining child processes up to five seconds to exit. If it observes any, it records their identities in `shutdown-children.json`. Surviving children fail the check.

## Automated macOS drag

Run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Gui -AutomatedDrag` on a logged-in Apple Silicon desktop with permission to post mouse events. Leave the pointer idle while the test runs. For the complete suite use `-Suite Integration -Stability -AutomatedDrag`. To reproduce on Actions, run **GUI Tests** manually with `automated_drag` enabled (the default). Pull requests keep the synthetic tracking loop.

The `automated-drag` case opens a visible AppKit window. An independent CoreGraphics driver checks the foreground process and window at the title bar, waits for AppKit to acknowledge a click in its empty content area, then drags the pointer about 120 points over two seconds. The observer requires at least two move notifications, 24 points of displacement, 1.5 seconds of samples during one press, increasing CEF work, at least three JavaScript replies equal to 42 and a confirmed release. Missing input permission, a stalled renderer or an unclean exit fails the run.

Keep `gui.json`, `drag.verified.json` and the `automated-drag/` directory together. The directory contains the window identity, driver events in `automation.json`, AppKit and script samples in `events.json`, logs and three window captures when permitted. Window-only captures show content. Use the sampled origins to check movement. The host comparison repeats verification after download and records the hashes under `gui.osx-arm64.automatedDrag`. This verifies system-driven movement with `physicalDrag=false`. The manual review remains separate.

## Interactive review

For each [Windows browser demo](#demo-applications), follow the link on the start page and open About. Check Back, Forward, Reload and the address after each action. Navigate with Enter and confirm that Stop is enabled during a slow load. Resize the window, type into a web page, and close both demos. Check that their CEF child processes exit.

Open a link that launches a separate window. Resize the main window and verify that its page fills the control, the popup retains its size and clicks reach the page under the pointer. In the WPF demo, right-click inside the popup, then click elsewhere in the same popup. Verify that the native menu closes. Reopen it and check Esc and menu commands separately. Close the popup and check that the main page still responds and uses its WPF context menu.

Run both Release executables concurrently. Minimize each demo and launch it again from the same build and from the other configuration. Verify that the original window returns to the foreground with its page intact, the new process exits successfully and no error dialog or extra Chromium window appears. Check that both demos can run together and that each starts again after closing.

On Windows select a Chinese IME and run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Gui -Interactive` at 100%, then start a fresh run at 150%. Each run prompts for official WPF, official WinForms, replacement WPF and replacement WinForms in order. Wait for the title to identify the backend and scale. Drag the window, hover over the editor to check for an I-beam, click once, compose `测试` with the IME, commit the candidate and press Enter. Each prompt waits up to two minutes. With Microsoft Pinyin, type `ceshi` and check that the candidate window appears by the caret from the first letter. Stay in the window until you commit. The WPF check requires preedit text before the final commit. Confirm placement visually even when that check passes. To reproduce background focus, keep another application in front while the WPF probe opens and closes its popups. Activate the probe by dragging its title bar and type directly if the editor already has focus. Check geometry, clipping, repaint during movement, compositor and graphics behavior. Keep both runs on the selected display. If another display is available, review cross-monitor movement separately.

On a logged-in macOS arm64 desktop run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Gui -Interactive`. Drag the titled probe window slowly by at least 24 points for two seconds. The `desktop-drag` case requires movement with the button down, at least three renderer replies and CEF work. The automated `tracking-loop` case covers a synthetic event loop. The window is a test fixture. Linux and macOS have no shipped desktop control or IME integration.

### Review evidence

Start from a clean checkout of the reviewed commit. Copy [win-x64.review.json](win-x64.review.json) or [osx-arm64.review.json](osx-arm64.review.json) to `artifacts/review.json`. For Windows set `rid` in the copy to the architecture under test. Enter the full commit SHA, reviewer, ISO date, display and Windows IME where applicable. For each run, set `report` to its `gui.json` path relative to the copy. Mark an observation `passed` only after reviewing all prompts for that run. Keep missing observations `pending` and record failures as `failed`. A timeout, forced cleanup or orphaned helper fails the run.

Run `python -B tests/Gui/desktop_review.py artifacts/review.json --commit <full-sha>` (use `python3` on macOS). Retain the signed review, raw reports, optional recording and the resulting `review.verified.json` together. The validator checks the build, both Windows DPI levels and input evidence or the physical drag on macOS. Its result applies only to the selected platform. Automated reports retain `desktopReview: pending`. Compare local and CI commits using the PR head and test merge trees when their SHAs differ.
