# DesktopProjection

One Windows 11 x64 .NET 10 host renders a local page or HTTPS site in WebView2.
Use PowerShell 7, .NET SDK 10.0.401 or a later patch in that feature band,
the x64 .NET 10 Desktop Runtime and WebView2 Evergreen.

```powershell
dotnet restore .\DesktopProjection.sln --locked-mode
dotnet build .\DesktopProjection.sln --no-restore
.\scripts\Start-Controlled.ps1 -Describe
.\scripts\Start-Controlled.ps1 -OpenControls
```

The first launch command lists displays and reports configuration errors without
showing a window. The second opens controls for the [offline input page](samples/InputLab/README.md).
Choose a display, acknowledge the experiment and press **Start selected surface**.
Pause from the panel, tray or **Ctrl+Alt+Shift+P**. Exit from the panel or tray.
The default is an ordinary preview window, not a desktop attachment.

## Project onto the desktop

The following opens controls for a single interactive Earth viewport across all
displays. Omit `-Layout SpanDisplays` for one display. Use `-Monitor` with the
display ID from `-Describe` and `-Region '24,24,900,600'` for a specific region
in physical pixels relative to that display's working area.

```powershell
.\scripts\Start-Controlled.ps1 -OpenControls -Backend WorkerWExperimental -Layout SpanDisplays -Source 'https://earth.google.com/web/'
```

- Above icons: the default `-IconLayer AboveIcons -Interaction Focused`.
- Behind icons: add `-IconLayer BehindIcons -Interaction Passive`. The page
  receives no input. Windows may retain its wallpaper window after exit.
- Mixed: add `-IconLayer PerDisplay -ForegroundMonitors '\\.\DISPLAY2','\\.\DISPLAY3'`
  to the span command, using the actual names of a nonempty subset of displays.
  Remaining displays stay behind icons. Browser-native menus and tooltips are
  unavailable in this mode. Pause before changing layers.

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

Node 22+ is for tests only. The last command exercises actual WebView2 windows
off-screen and needs an unlocked local session. Without switches it runs just
the policy and lifecycle checks. SDK outputs and test reports go under
`artifacts\build`; no published binaries or earlier hosts are required.
