# DesktopProjection handoff

2026-12-31. `src\DesktopProjection` is the program. The [README](../../README.md)
covers building, launching and checking it. The .NET 9 host, recovery utility,
research and historical traces are preserved in the local 2026-12-29 snapshot,
outside the source tree. They are not build dependencies.

The cleanup below is committed on `main` (building on `492dbb6`).

## Placement

`Preview`, `AboveIcons`, `BehindIcons` and `Mixed` are the only modes. Placement decides
both where the page appears and whether it receives input. The program chooses the size:
a desktop page fills the working area, and a Mixed page also covers the area under the
taskbar on secondary displays. The user does not want size or taskbar options to combine.

The independent overlay (`DesktopOverlay`, `Auto`), its window policies and the separate
input selector were removed. The overlay was not topmost, had no taskbar button and
could not be brought back once covered. `DesktopCompanion` hid it whenever another
application was in the foreground, even on another display, and
`DesktopAnchoredExperimental` polled the window order and stopped the page when it
changed. Attachment to the desktop gives that behavior without either.

DesktopHUD's topmost drawing and media workspace is a separate application.

## Accepted behavior

In the two-display trial the user accepted clicking the page once after unlocking, no
browser menu in Mixed placement, and typing going only to the foreground application
even if the page also shows a text cursor. Do not force focus on resume.

## Code

- `WebViewSurface` owns navigation, browser policy and window loss. `ProjectionSurface`
  hosts a windowed WebView2; `PerDisplaySurface` routes input to one composition
  controller shown by two masked windows. Both are created in `ControlPanel.CreateSurface`.
- When Explorer ends, Windows destroys the attached windows with `WM_NCDESTROY` only,
  without `WM_DESTROY`. Window loss is therefore detected there, not in `HandleDestroyed`.
- The controls do not stay attached to the console they were started from. Windows ends
  every attached process with exit code 0xC000013A when that console closes.
- Browser data is in `%LOCALAPPDATA%\DesktopProjection\WebView2`. Earlier builds used
  `DesktopProjection\Controlled\WebView2`; it is left in place and not imported.

The window checks run on a hidden Windows desktop with a stand-in `Progman`, so they use
the real attachment code without Explorer. They include ending the desktop process.

## Next

Google Earth across full displays, a File Explorer folder view, and choosing for each
display whether the page is above the icons, behind them or absent. Write the folder view
as its own `IProjectionSurface`. Let the per-display choice replace the One display, All
displays and Mixed selectors instead of adding a fifth placement. See [open checks](BACKLOG.md).

The README graphics are plain SVG files in `docs\images`. Do not add screenshots.
