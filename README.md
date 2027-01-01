<p align="center"><img src="docs/images/logo.svg" width="120" alt="DesktopProjection logo"></p>
<h1 align="center">DesktopProjection</h1>
<p align="center">Show a local page or HTTPS site in a window or on the Windows desktop.</p>
<p align="center">
  <a href="#run">Run</a> ·
  <a href="#project-onto-the-desktop">Project onto the desktop</a> ·
  <a href="#when-something-stops">When something stops</a> ·
  <a href="#check-the-build">Check the build</a> ·
  <a href="samples/InputLab/README.md">Input test page</a>
</p>

DesktopProjection shows one page with WebView2. Choose where it appears under
**Show in**. It is not a topmost HUD: application windows can always cover the page.

| Show in | `-Placement` | Where the page appears |
|---|---|---|
| Preview window | `Preview` | A regular window with a title bar. This is the default. |
| Desktop, above icons | `AboveIcons` | On the desktop, covering the icons. The page receives input. |
| Desktop, behind icons | `BehindIcons` | Between the icons and the wallpaper. The page receives no input. |
| Desktop, mixed by display | `Mixed` | One page across all displays: above the icons on the displays you choose, behind them on the others. |

<table>
  <tr>
    <th width="33%">Above icons</th>
    <th width="33%">Behind icons</th>
    <th width="33%">Mixed</th>
  </tr>
  <tr>
    <td><img src="docs/images/above.svg" width="260" alt="Web page covering the desktop icons"></td>
    <td><img src="docs/images/behind.svg" width="260" alt="Desktop icons on top of a web page"></td>
    <td><img src="docs/images/mixed.svg" width="260" alt="One web page across two displays"></td>
  </tr>
</table>

The desktop placements attach the page to Explorer's own desktop window. Windows
does not document this, so they ask for your approval and work only in a local session.

## Run

Use x64 Windows 11 build 22621 or newer, PowerShell 7, .NET SDK 10.0.401 or a later
patch in that feature band, the x64 .NET 10 Desktop Runtime and WebView2 Evergreen.

```powershell
git clone https://github.com/GouQi12138/DesktopProjection.git
cd DesktopProjection
dotnet restore .\DesktopProjection.sln --locked-mode
dotnet build .\DesktopProjection.sln --no-restore
.\scripts\Start-Projection.ps1
```

The last command opens the controls; nothing is shown until you press **Start**.
The script fills in the [offline input page](samples/InputLab/README.md). If you open
`DesktopProjection.exe` directly, enter an `https://` address or choose a file first.

**Stop (closes page)**, the tray menu and **Ctrl+Alt+Shift+P** close the page even if it
is busy. Start loads it again. Locking Windows hides the page, and unlocking brings
the same page back.

To get a folder that runs without the repository, use
`dotnet publish .\src\DesktopProjection -c Release -o <folder>`.

## Project onto the desktop

```powershell
$displays = (.\scripts\Start-Projection.ps1 -Describe | ConvertFrom-Json).displays
$displays | Format-Table id, primary, dpi

# One page across all displays, above the icons
.\scripts\Start-Projection.ps1 -Placement AboveIcons -Layout SpanDisplays -Source 'https://earth.google.com/web/'

# The same page, but behind the icons except on the second display
.\scripts\Start-Projection.ps1 -Placement Mixed -ForegroundMonitors $displays[1].id -Source 'https://earth.google.com/web/'
```

`-Describe` prints the configuration, session and displays as JSON without opening
anything. Exit code 2 reports an invalid option. Exit code 3 means that this
configuration cannot start; `failure` in the output gives the reason.

On the desktop a page fills the display's working area; in Mixed placement it also
continues under the taskbar on secondary displays. Add `-Monitor` with a display
ID to use another display, or `-Region '24,24,900,600'` for x,y,width,height in physical
pixels inside that area. The controls offer the same choices.

- After unlocking, click the page once before typing. It does not take the focus by itself.
- Keys go only to the application in the foreground, even if the page also shows a text cursor.
- In Mixed placement a drag starts above the icons and continues across displays until
  you release it. Browser menus, tooltips, pop-up lists and browser shortcuts are
  unavailable, and files cannot be dropped onto the page.
- After a page behind the icons, Windows may keep its own wallpaper window open.

Navigation outside the chosen local folder or HTTPS origin is blocked and stops the
page. Pop-ups, permission requests and downloads are denied with a notice.

## When something stops

The first line of the controls gives the reason. `SurfaceClosed` means that you closed
the preview window. `SurfaceWindowLost` means that Windows destroyed the page's window,
for example because Explorer ended; press **Start** when the desktop is back.

If the **controls themselves disappear**, record the next run from a PowerShell terminal:

```powershell
.\scripts\Start-Projection.ps1 -TraceLifetime
```

Use the same options as in the run being examined, and keep the terminal open until the
program has closed. Closing the terminal ends the recording, not the program. Each run
writes a log under `artifacts\build\lifetime` with states, notice and failure codes,
display IDs and the exit code, but no page addresses. **Exit** normally records
`reason=HostClosed` and then `exit code=0`. Without an `exit code` line, the recording
ended before the program did; that is not evidence of a crash.

## Check the build

```powershell
.\scripts\Test-Workspace.ps1 -RequireClean
node --test .\tests\InputLab.Tests.cjs
.\scripts\Test-Projection.ps1 -WindowChecks
```

Rebuild after editing the program or the samples: the scripts run the existing build.
Add `-Configuration Release` to use the Release build. Node 22+ is for tests only.

`-WindowChecks` uses real WebView2 pages and the real attachment code on a separate
Windows desktop that is never shown, with a stand-in for Explorer's desktop window. It
does not touch your desktop, needs an unlocked local session and takes about two
minutes. It does not prove that physical input, remote sessions or Explorer itself
behave the same; see the [open checks](ClaudeProjects/desktop-projection/BACKLOG.md).

Use a short checkout path such as `C:\Projects\DesktopProjection`. WebView2 159 kept
local storage across a restart with 143- and 180-character profile paths, but lost it
at 204 characters. If a check reports lost page data, look at `profileDirectory` in its
JSON report next to the checks program and rerun from a shorter path.
