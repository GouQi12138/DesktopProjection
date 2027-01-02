<p align="center"><img src="docs/images/logo.svg" width="120" alt="DesktopProjection logo"></p>
<h1 align="center">DesktopProjection</h1>
<p align="center">Show Google Earth, File Explorer folders, Windows Task Manager or a web page on selected Windows displays.</p>
<p align="center">
  <a href="#run">Run</a> ·
  <a href="#project-onto-the-desktop">Project onto the desktop</a> ·
  <a href="#when-something-stops">When something stops</a> ·
  <a href="#check-the-build">Check the build</a> ·
  <a href="samples/InputLab/README.md">Input test page</a>
</p>

Choose a **Preset**, then **Preview window** or **Desktop** under **Show in**.
Application windows can cover desktop projections. The program does not change
Windows taskbar settings or move an existing Explorer window.

| Preset | `-Preset` | What appears |
|---|---|---|
| Google Earth | `GoogleEarth` | One globe across the selected working areas. Requires internet access. |
| File Explorer | `FileExplorer` | Choose a local folder. Each selected screen has a native Windows folder view with independent navigation. The taskbar area stays clear. Actions affect real files. |
| Task Manager | `TaskManager` | Windows Task Manager itself, one new window per selected display. Requires an administrator launch. |
| Web page or local file | `WebPage` | One WebView2 page from an HTTPS address or file. Preview is the default for this preset. |

For **Desktop**, set each display to **Above icons · interactive**, **Behind icons ·
background only** or **Off**. Off leaves that display alone. Only the interactive
displays receive input for the projection. Stop before changing displays or content.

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

Desktop placements attach the program's windows to Explorer's desktop. Windows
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

The script preselects the [offline input page](samples/InputLab/README.md).
Opening `DesktopProjection.exe` without arguments recalls your last successful
projection, but does not start it. Check the stop hotkey, approve desktop
attachment if applicable, then press **Start**.

For **Task Manager**, exit the normal controls, right-click `DesktopProjection.exe`
and choose **Run as administrator**. This selects Task Manager. Pick the displays,
approve desktop attachment and press **Start**. The program never elevates itself.
Only Task Manager is allowed in this mode. Reopen normally for web pages or folders.

**Minimize** hides the controls in the system tray without stopping the projection.
Look under the hidden icons arrow for the teal layers. Double-click the icon to
reopen the controls, or right-click for **Start last projection**, **Stop** and
**Exit**. The Start command shows the preset and display modes. Clicking it
confirms that exact setup. If the source, settings or physical displays differ,
review the controls instead. Closing the controls with **×** exits the program.

Opening the program again without arguments restores the running panel at the
same privilege level. Explicit options open a separate panel. Normal and
administrator launches each remember one setup under `%LOCALAPPDATA%\DesktopProjection`,
protected by your Windows account. Only a successful start replaces it.

**Stop**, tray Stop and **Ctrl+Alt+Shift+P** close the projection on all its displays.
Start opens it again. Locking Windows hides the projection. Unlocking restores the
same views if the session and displays still match. Click again to resume typing.

To get a folder that runs without the repository, use
`dotnet publish .\src\DesktopProjection -c Release -o <folder>`.

## Project onto the desktop

```powershell
$displays = (.\scripts\Start-Projection.ps1 -Describe | ConvertFrom-Json).displays
$displays | Format-Table id, primary, dpi

# Above the icons on every display
.\scripts\Start-Projection.ps1 -Preset GoogleEarth -Layout SpanDisplays

# Two selected displays: background on the first, interactive on the second
.\scripts\Start-Projection.ps1 -Preset GoogleEarth -Monitor $displays[0].id,$displays[1].id -Placement Mixed -ForegroundMonitors $displays[1].id

# Open controls for a folder view on the second display
.\scripts\Start-Projection.ps1 -Preset FileExplorer -Source (Resolve-Path .\samples).Path -Monitor $displays[1].id

# From an administrator terminal: Windows Task Manager behind the icons
.\scripts\Start-Projection.ps1 -Preset TaskManager -Placement BehindIcons
```

`-Describe` prints the configuration, session and displays as JSON without opening
anything. `targets` gives each selected display's placement and physical bounds.
Exit code 2 reports an invalid option or source. Exit code 3 means that this
configuration cannot start; `failure` in the output gives the reason.

The command-line `-Placement` values are `Preview`, `AboveIcons`, `BehindIcons`
and `Mixed`. A list of display IDs in `-Monitor` selects a subset. Without it,
a single view uses the primary display and a span uses all displays. `Mixed`
requires both layers and spans the selected displays. `GoogleEarth`,
`FileExplorer` and `TaskManager` default to `AboveIcons` and set their own size.

At **Start**, the program reads each display's Windows working area, which excludes
space reserved for taskbars. It sizes the page **before** the browser lays it out.
For example, two aligned 2560 × 1440 displays with 48 pixels reserved at the bottom
give one 5120 × 1392 page. An aligned row uses the common top and bottom edges;
an aligned column uses the common left and right edges. A single page can still
have hidden portions at internal gaps or on staggered displays. Native views use
their own display's entire working area.

The program does not poll the taskbar or change its settings. A change to a
display or its working area stops the projection; an unrelated Windows setting
does not. Stop before changing
taskbar settings, then **Refresh**, review the display choices and start again.
If Windows reserves no space for an auto-hidden taskbar, the working area can
be the whole display. For `WebPage` only, `-Region '24,24,900,600'` specifies
x,y,width,height in physical pixels inside one display's working area.

- Google Earth may show a first-use announcement. Press **Esc** in the interactive
  view to dismiss it. For background-only use, try the preview first.
- In File Explorer, use Backspace or the mouse Back and Forward buttons to
  navigate. If a folder cannot be opened after startup, the other views stay open.
- On an interactive display, Task Manager's controls act on the real system.
  Stop closes the projected instances and puts back the window position that Task
  Manager had saved before, so that it does not open at the size of the display.
  Other Task Manager preferences are left alone.
- Keys go only to the application in the foreground, even if the page also shows a text cursor.
- In a mixed web projection a drag starts above the icons and continues across displays until
  you release it. Browser menus, tooltips, pop-up lists and browser shortcuts are
  unavailable, and files cannot be dropped onto the page.
- After a page behind the icons, Windows may keep its own wallpaper window open.

For web pages, navigation outside the chosen local folder or HTTPS origin is blocked
and stops the page. Pop-ups, permission requests and downloads are denied with a
notice. File Explorer is a native file browser, not a web page or a sandbox.

## When something stops

If a projection stops unexpectedly while the controls are hidden, click the tray
notification to reopen them. The first line gives the reason. `SurfaceClosed` means that you closed
the preview window. `SurfaceWindowLost` means a projection window or its desktop
was lost. All views in the projection close together. Press **Start** when the desktop is back.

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

`-WindowChecks` uses offline WebView2 pages, native folder views and test windows in separate processes on a separate
Windows desktop that is never shown, with a stand-in for Explorer's desktop window. It
does not touch your desktop, needs an unlocked local session and takes about two
minutes. It does not prove that physical input, remote sessions or Explorer itself
behave the same; see the [open checks](ClaudeProjects/desktop-projection/BACKLOG.md).

To check **real** Task Manager on the hidden desktop, use an administrator
terminal with two displays and run `DesktopProjection.Checks.exe --task-manager-smoke Native`
from the checks output directory. The default checks never start Task Manager.

The Google Earth checks are separate because they load the live site in a fresh
test profile. `.\scripts\Test-Projection.ps1 -Earth Single` checks working-area
rendering. Use `-Earth Mixed` on a two-display system to also check that a wheel
event on the interactive side reduces the camera distance. Neither uses the
physical mouse or changes your desktop.

Use a short checkout path such as `C:\Projects\DesktopProjection`. WebView2 159 kept
local storage across a restart with 143- and 180-character profile paths, but lost it
at 204 characters. If a check reports lost page data, look at `profileDirectory` in its
JSON report next to the checks program and rerun from a shorter path.
