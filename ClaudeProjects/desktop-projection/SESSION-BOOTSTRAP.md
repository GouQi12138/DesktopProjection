# DesktopProjection handoff

2027-01-01. `src\DesktopProjection` is the program. The [README](../../README.md)
covers building, launching and checking it. The .NET 9 host, recovery utility,
research and historical traces are preserved in the local 2026-12-29 snapshot,
outside the source tree. They are not build dependencies.

The cleanup (`af7c991`) and the presets that follow it are committed on `main`.

## Placement

`Preview`, `AboveIcons`, `BehindIcons` and `Mixed` are the only placements. The
desktop picker maps each display to interactive, background or off. Each Start
takes a fresh Windows working-area snapshot. The web viewport is sized before
layout, including Google Earth and the secondary display in Mixed. Aligned rows
use common vertical limits; aligned columns use common horizontal limits.
Staggered displays retain masks. Native views fill each selected working area.
There is no taskbar polling or system settings change. The user does not want separate
size or taskbar options.

The independent overlay (`DesktopOverlay`, `Auto`), its window policies and the separate
input selector were removed. The overlay was not topmost, had no taskbar button and
could not be brought back once covered. `DesktopCompanion` hid it whenever another
application was in the foreground, even on another display, and
`DesktopAnchoredExperimental` polled the window order and stopped the page when it
changed. Attachment to the desktop gives that behavior without either.

DesktopHUD's topmost drawing and media workspace is a separate application.

## Accepted behavior

The operator accepted web projection and sizing around the taskbars at Start.
Changing taskbar settings during projection is a separate [open issue](BACKLOG.md).
The operator confirmed File Explorer in Preview and above the icons on DISPLAY2,
and native Windows Task Manager projection with DesktopProjection run as administrator.

In the two-display trial the user accepted clicking the page once after unlocking, no
browser menu in Mixed placement, and typing going only to the foreground application
even if the page also shows a text cursor. Do not force focus on resume.

## Code

- `ProjectionWindow` owns lifetime and window loss; `WebViewContent` owns browser
  policy. `ProjectionSurface` hosts a windowed WebView2; `PerDisplaySurface` routes
  input to one composition controller shown by two masked windows.
- `DisplayWindows` groups native views. `DesktopWindow` must first set layer
  opacity **after** attachment. In a two-process test, setting it before
  `SetParent` left the parent image transparent despite a painted child.
  Reading only the folder's own pixels cannot detect this.
- `ExplorerSurface` uses `IExplorerBrowser` per display. Release it before its
  child window is destroyed. Only an initial navigation failure stops the group.
- `TaskManagerSurface` launches the system Task Manager per display and embeds
  only the new process's window. `ProjectionPolicy` permits only this preset
  when elevated. The host never requests elevation. Task Manager saves the projected
  bounds as its own window position (`FullPosition` in its `settings.json`), so
  releasing the surface restores that one value.
- Control panel labels fill their cells so restoring the panel reflows the action row.
- When Explorer ends, Windows destroys the attached windows with `WM_NCDESTROY` only,
  without `WM_DESTROY`. Window loss is therefore detected there, not in `HandleDestroyed`.
- The controls do not stay attached to the console they were started from. Windows ends
  every attached process with exit code 0xC000013A when that console closes.
- Browser data is in `%LOCALAPPDATA%\DesktopProjection\WebView2`.

The window checks run on a hidden Windows desktop with a stand-in `Progman`, so they use
the real attachment code without Explorer. They include ending the desktop process.

## Verification

Use `.\scripts\Test-Projection.ps1 -WindowChecks` for offline coverage, including
minimize/restore, folder navigation, cross-process test windows, lock retention,
lost windows and restart. The [README](../../README.md) covers the separate
administrator check with real Task Manager. Use
`-Earth Single` or `-Earth Mixed` separately for the live site in a fresh profile.
The mixed check sends a wheel event to the test renderer and compares camera
distance, not animation. Real desktop input is a [manual check](BACKLOG.md).

The README graphics are plain SVG files in `docs\images`. Do not add screenshots.
