#requires -Version 7.0

<#
.SYNOPSIS
Run the checks of the built program.
.PARAMETER WindowChecks
Also check real windows and pages. This takes about two minutes. They run on a separate Windows desktop that is never
shown, with a stand-in for Explorer's desktop window.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$WindowChecks
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$exe = Join-Path (Split-Path $PSScriptRoot) "artifacts\build\bin\DesktopProjection.Checks\$($Configuration.ToLowerInvariant())_win-x64\DesktopProjection.Checks.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "Build the $Configuration configuration first." }
& $exe --unit
if ($LASTEXITCODE -eq 0 -and $WindowChecks) { & $exe --windows }
exit $LASTEXITCODE