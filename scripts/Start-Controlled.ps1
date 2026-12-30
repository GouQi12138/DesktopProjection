#requires -Version 7.0

<#
.SYNOPSIS
Describe the built host or open its controls. A surface always requires explicit consent and Start.
.PARAMETER Describe
Print configuration and display JSON without registering a hotkey. Exit 3 reports a refusal in that JSON.
.PARAMETER OpenControls
Open the panel with the selected options; defaults to the offline InputLab preview.
.PARAMETER Region
x,y,width,height in physical pixels relative to the selected display's working area.
.EXAMPLE
$info = .\scripts\Start-Controlled.ps1 -Describe | ConvertFrom-Json
$info.displays | Format-Table id, primary, dpi
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Auto', 'PreviewWindow', 'DesktopOverlay', 'WorkerWExperimental')]
    [string]$Backend = 'PreviewWindow',
    [ValidateSet('Passive', 'Pointer', 'Focused')]
    [string]$Interaction = 'Focused',
    [ValidateSet('Ordinary', 'DesktopCompanion', 'DesktopAnchoredExperimental')]
    [string]$WindowPolicy = 'Ordinary',
    [ValidateSet('SelectedDisplay', 'SpanDisplays')]
    [string]$Layout = 'SelectedDisplay',
    [ValidateSet('AboveIcons', 'BehindIcons', 'PerDisplay')]
    [string]$IconLayer = 'AboveIcons',
    [string[]]$ForegroundMonitors,
    [string]$Monitor,
    [string]$Region,
    [uri]$Source,
    [string]$Hotkey = 'Ctrl+Alt+Shift+P',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$Describe,
    [switch]$OpenControls
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Describe -and $OpenControls) {
    throw 'Choose -Describe or -OpenControls, not both.'
}
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'prototypes\DesktopProjection.Controlled\DesktopProjection.Controlled.csproj'
$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.AddRange([string[]]@('--backend', $Backend, '--interaction', $Interaction, '--window-policy', $WindowPolicy, '--layout', $Layout, '--icon-layer', $IconLayer, '--hotkey', $Hotkey))
if ($Monitor) { $arguments.AddRange([string[]]@('--monitor', $Monitor)) }
if ($ForegroundMonitors) { $arguments.AddRange([string[]]@('--foreground-monitors', ($ForegroundMonitors -join ','))) }
if ($Region) { $arguments.AddRange([string[]]@('--region', $Region)) }
if ($null -ne $Source) {
    if (-not $Source.IsAbsoluteUri) { throw 'The source must be an absolute local file or HTTPS URI.' }
    $arguments.AddRange([string[]]@('--source', $Source.AbsoluteUri))
}
$operation = 'Describe configuration/session/runtime with hidden DPI probes; no visible windows or hotkey registration'
if ($OpenControls) {
    $operation = 'Open native controls only; showing a surface requires consent and Start in the UI'
} else {
    $arguments.Add('--describe')
}
if ($PSCmdlet.ShouldProcess($project, $operation)) {
    Push-Location $root
    try {
        & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- @arguments
        if ($LASTEXITCODE -in 2, 3) { exit $LASTEXITCODE }
        if ($LASTEXITCODE -ne 0) {
            throw "Controlled host exited with code $LASTEXITCODE. Read its structured failure and ensure the selected configuration is built."
        }
    }
    finally { Pop-Location }
}
