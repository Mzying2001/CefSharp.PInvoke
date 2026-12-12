# Desktop checks

Use `pwsh ./eng/pinvoke/verify.ps1 -Rid <rid> -Suite Gui` on a matching host with the [integration prerequisites](../../AGENTS.md). The pull request, manual and nightly workflows run the Windows checks and the same Linux and macOS scenarios inside Integration. The scheduled workflow takes effect on the default branch. Interactive checks run separately on a logged-in desktop.

| RID | Automatic checks | Evidence under `artifacts/<rid>/` |
| --- | --- | --- |
| win-x64 | Official and replacement WPF CPU paint at two sizes, both key overloads, composition updates and callback bounds, WinForms HWND parent, resize, PNG, key input and disposal | `controls/<run>/results/gui.json`, `contracts.json` and PNGs in both result directories |
| linux-x64 | X11 via Xvfb, 1× and 2× OSR, scaled popup bounds and dismissal | `integration/<run>/gui.json` and per-case PNGs |
| osx-arm64 | Signed lifecycle app, scaled OSR and popup, AppKit modal and event tracking loops | `integration/<run>/gui.json` and per-case PNGs |

Check solid interiors and the split at half width against exact RGB `db3412` and `2468bc`. Compare popup dimensions to the view coordinates multiplied by the scale. Exclude text glyphs and their antialiased edges from color comparison. During visual review allow smoothing differences within the same text bounds, and reject clipped or displaced text. A WebGL renderer string and a GPU process are diagnostics. WPF uses CPU OSR.

## Interactive review

On Windows run `pwsh ./eng/pinvoke/verify.ps1 -Rid win-x64 -Suite Gui -Interactive`. Select a Chinese IME before starting. When prompted, drag the WPF window, click the editor, compose `测试` and press Enter after committing. Repeat for the WinForms window. Each prompt waits up to two minutes. Check that the candidate window follows the caret. Repeat at 150% scaling and move between monitors with different scaling where available. Check the split, clipping, focus, composition and repaint during movement. The report records movement, DPI and composition. Review the compositor and GPU on the real desktop.

On a logged-in macOS arm64 desktop run `pwsh ./eng/pinvoke/verify.ps1 -Rid osx-arm64 -Suite Gui -Interactive`. Drag the titled probe window slowly by at least 24 points for two seconds. The fixture samples movement with the button down, checks at least three renderer replies during the drag and requires CEF work. A synthetic tracking loop alone cannot satisfy this check. The window is a test fixture. Linux and macOS have no shipped desktop control or IME integration.

Retain a recording or signed review alongside the run. Record the commit, OS, display, scaling, graphics adapter, IME, host, reviewer, date, each check and its result. Keep the desktop review pending until evidence is available. A failed check, timeout, forced cleanup or orphaned helper fails the run.
