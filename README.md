# DesktopProjection

One Windows 11 x64 .NET 10 host renders a local page or HTTPS site in WebView2.
Use PowerShell 7, .NET SDK 10.0.401 or a later patch in that feature band,
the x64 .NET 10 Desktop Runtime and WebView2 Evergreen.

```powershell
dotnet restore .\DesktopProjection.sln --locked-mode
dotnet build .\DesktopProjection.sln --no-restore
$info = .\scripts\Start-Controlled.ps1 -Describe | ConvertFrom-Json
$info.displays | Format-Table id, primary, dpi
.\scripts\Start-Controlled.ps1 -OpenControls
```

`-Describe` uses hidden display probes. On exit 3, read `$info.failure` for the
configuration, session or runtime refusal. `-OpenControls` defaults to an ordinary
preview of the [offline input page](samples/InputLab/README.md), not a desktop attachment.
Choose a display, review the stop hotkey and consent, then press **Start surface**.
**Stop (closes page)**, tray Stop or **Ctrl+Alt+Shift+P** releases the page;
Start reloads it. A lock can retain the page for validated unlock. Exit from the panel or tray.

## Project onto the desktop

The following opens controls for a single interactive Earth viewport across all
displays. Omit `-Layout SpanDisplays` for one display. Use `-Monitor` with the
parsed display ID (e.g. `-Monitor $info.displays[0].id`) and `-Region '24,24,900,600'`
for x,y,width,height in physical pixels relative to the display's working area.
The panel also offers **Fill working area** and **Auto**. Pointer-only mode is not implemented.

```powershell
.\scripts\Start-Controlled.ps1 -OpenControls -Backend WorkerWExperimental -Layout SpanDisplays -Source 'https://earth.google.com/web/'
```

- Above icons: the default `-IconLayer AboveIcons -Interaction Focused`.
- Behind icons: add `-IconLayer BehindIcons -Interaction Passive`. The page
  receives no input. Windows may retain its wallpaper window after exit.
- Mixed: add `-IconLayer PerDisplay -ForegroundMonitors '\\.\DISPLAY2','\\.\DISPLAY3'`
  to the span command. Select at least one foreground display and leave at least one
  behind icons. New gestures start only above icons; a captured drag keeps moving
  across boundaries until release or cancellation. A desktop menu or cancelled
  drag no longer closes the page. The projection does not accept file drops.
  Native browser menus, tooltips,
  pop-up select lists and browser shortcuts are unavailable. Stop before changing layers.

Navigation outside the chosen local folder or HTTPS origin is blocked and stops
the page. Pop-ups, permission requests and downloads are denied with a notice.
An interrupted navigation that never replaced an existing page leaves it open.
If a graphics, utility or sandbox helper exits, the host shows a notice and
keeps the page open. Browser or renderer failures still stop the projection.

`WorkerWExperimental` attaches an application window to Explorer in a local
session only. It requires additional consent. `DesktopOverlay` is an independent
window instead; it does not guarantee desktop residency after Win+D.
Do not assume physical input, remote sessions or display changes work from a
successful off-screen test.

## Check the build

```powershell
.\scripts\Test-Workspace.ps1 -RequireClean
node --test .\tests\InputLab.Tests.cjs
.\scripts\Test-Controlled.ps1 -RendererSmoke -PerDisplaySmoke
```

Rebuild after editing host or sample files: the scripts run previously built output.
Node 22+ is for tests only. The last command exercises actual WebView2 windows
off-screen and needs an unlocked local session. Without switches it runs just
the policy and lifecycle checks. SDK outputs and test reports go under
`artifacts\build`; no published binaries or earlier hosts are required.

Use a short checkout path such as `C:\Projects\DesktopProjection` for lifecycle
checks. WebView2 159 retained local storage across restart with 143- and
180-character test profile paths, but lost it at 204 characters. If a restart
reports missing profile data, check `profileDirectory` in the test report
and rerun from a shorter path. These measurements are not a universal limit.

Run the additional anchored checks with an ordinary application foreground,
not with the desktop raised by Win+D. Both use experimental desktop anchoring,
which can [stop on window-order changes](ClaudeProjects/desktop-projection/BACKLOG.md).

```powershell
.\scripts\Test-Controlled.ps1 -LifecycleSmoke -SpanSmoke
```
