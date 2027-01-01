#requires -Version 7.0

<#
.SYNOPSIS
Open the controls of the built program. A page starts only after you press Start.
.PARAMETER Source
https:// address or full path of a local file. Default: the offline InputLab test page.
.PARAMETER Region
x,y,width,height in physical pixels inside the display's working area.
.PARAMETER Describe
Only print the configuration, session and displays as JSON. Exit code 3 means that this configuration cannot start.
.PARAMETER TraceLifetime
Record states, codes and the exit code in artifacts\build\lifetime. Keep the terminal open until the program has closed.
.EXAMPLE
(.\scripts\Start-Projection.ps1 -Describe | ConvertFrom-Json).displays | Format-Table id, primary, dpi
.EXAMPLE
.\scripts\Start-Projection.ps1 -Placement Mixed -ForegroundMonitors '\\.\DISPLAY2' -Source 'https://earth.google.com/web/'
#>
[CmdletBinding(DefaultParameterSetName = 'Open')]
param(
    [ValidateSet('Preview', 'AboveIcons', 'BehindIcons', 'Mixed')]
    [string]$Placement = 'Preview',
    [ValidateSet('SelectedDisplay', 'SpanDisplays')]
    [string]$Layout,
    [string[]]$ForegroundMonitors,
    [string]$Monitor,
    [string]$Region,
    [string]$Source = (Join-Path (Split-Path $PSScriptRoot) 'samples\InputLab\index.html'),
    [string]$Hotkey,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [Parameter(ParameterSetName = 'Describe')]
    [switch]$Describe,
    [Parameter(ParameterSetName = 'Open')]
    [switch]$TraceLifetime
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$build = Join-Path (Split-Path $PSScriptRoot) 'artifacts\build'
$exe = Join-Path $build "bin\DesktopProjection\$($Configuration.ToLowerInvariant())_win-x64\DesktopProjection.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "Build the $Configuration configuration first." }

$arguments = @('--placement', $Placement)
$optional = [ordered]@{
    '--source' = $Source
    '--layout' = $Layout
    '--foreground-monitors' = $ForegroundMonitors -join ','
    '--monitor' = $Monitor
    '--region' = $Region
    '--hotkey' = $Hotkey
}
foreach ($name in $optional.Keys) { if ($optional[$name]) { $arguments += $name, $optional[$name] } }
if ($Describe) { $arguments += '--describe' }

$trace = $null
if ($TraceLifetime) {
    $directory = New-Item -ItemType Directory -Force (Join-Path $build 'lifetime')
    $trace = Join-Path $directory ('host-{0:yyyyMMdd-HHmmss-fff}-{1}.log' -f (Get-Date), $PID)
    Write-Host "Keep this terminal open. Lifetime trace: $trace"
}
function Write-Trace([string]$Text) {
    if ($trace) { Add-Content -LiteralPath $trace -Value ('{0:O} {1}' -f (Get-Date), $Text) }
}

# Only states, codes and display names: never page addresses or messages.
function Format-Record([System.Collections.IDictionary]$Record) {
    $values = [ordered]@{}
    foreach ($key in 'state', 'generation', 'reason', 'placement', 'layout') { $values[$key] = $Record[$key] }
    if ($plan = $Record['plan']) {
        $values['displays'] = $plan['displays'].ForEach({ $_['id'] }) -join ','
        $values['aboveIconsOn'] = $plan['foregroundDisplays']?.Where({ $_ }) -join ','
    }
    foreach ($key in 'notice', 'failure') {
        if ($detail = $Record[$key]) {
            $values[$key] = $detail['code']
            $values['nativeCode'] = $detail['nativeCode']
        }
    }
    $values.Keys.Where({ "$($values[$_])" }).ForEach({ "$_=$($values[$_])" }) -join ' '
}

Write-Trace "start version=$((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion) configuration=$Configuration"
& $exe @arguments 2>&1 | ForEach-Object {
    $line = "$_"
    if ($trace -and $line.StartsWith('{')) { Write-Trace (Format-Record (ConvertFrom-Json $line -AsHashtable)) }
    if ($_ -is [System.Management.Automation.ErrorRecord]) { [Console]::Error.WriteLine($line) } else { $line }
}
Write-Trace "exit code=$LASTEXITCODE"
exit $LASTEXITCODE