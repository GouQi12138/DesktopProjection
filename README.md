<p align="center"><img src="docs/images/logo.svg" width="120" alt="DesktopProjection logo"></p>
<h1 align="center">DesktopProjection</h1>
<p align="center">Show a local page or HTTPS site in a window or on the Windows desktop.</p>
<p align="center">
  <a href="#run">Run</a> ·
  <a href="#project-onto-the-desktop">Project onto the desktop</a> ·
  <a href="#check-the-build">Check the build</a> ·
  <a href="samples/InputLab/README.md">Input test page</a>
</p>

The page opens in an ordinary preview window by default. You can also attach it to
the desktop in one of three ways. Desktop attachment is experimental, asks for your
consent and works only in a local session.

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
  <tr>
    <td align="center" valign="top">The page covers the icons and is interactive.</td>
    <td align="center" valign="top">The page sits behind the icons and receives no input.</td>
    <td align="center" valign="top">One page spans all displays. You choose the displays where it is above the icons.</td>
  </tr>
</table>

## Run

Use x64 Windows 11 build 22621 or newer, PowerShell 7, .NET SDK 10.0.401 or a later
patch in that feature band, the x64 .NET 10 Desktop Runtime and WebView2 Evergreen.

```powershell
git clone https://github.com/GouQi12138/DesktopProjection.git
cd DesktopProjection
dotnet restore .\DesktopProjection.sln --locked-mode
dotnet build .\DesktopProjection.sln --no-restore
$info = .\scripts\Start-Controlled.ps1 -Describe | ConvertFrom-Json
$info.displays | Format-Table id, primary, dpi
.\scripts\Start-Controlled.ps1 -OpenControls
```

`-Describe` uses hidden display probes. On exit 3, read `$info.failure` for the
configuration, session or runtime refusal. `-OpenControls` defaults to an ordinary
preview of the [offline input page](samples/InputLab/README.md), not a desktop attachment.
Choose a display, check the stop hotkey, tick the consent box, then press **Start surface**.
**Stop (closes page)**, tray Stop or **Ctrl+Alt+Shift+P** releases the page;
Start reloads it. A lock can retain the page for validated unlock. Exit from the panel or tray.

## Project onto the desktop

The following opens controls for a single interactive Earth viewport across all
displays. For one display, omit `-Layout SpanDisplays`. You can then add `-Monitor`
with a display ID (e.g. `-Monitor $info.displays[0].id`) and `-Region '24,24,900,600'`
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
