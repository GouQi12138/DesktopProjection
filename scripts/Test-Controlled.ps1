#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$RendererSmoke,
    [switch]$PresentationSmoke,
    [switch]$AnchoredSmoke,
    [switch]$LifecycleSmoke,
    [switch]$EarthSmoke,
    [switch]$SharedSceneProbe,
    [switch]$MaskedSceneProbe,
    [switch]$PerDisplaySmoke,
    [switch]$SpanSmoke,
    [switch]$ShellRendererSmoke,
    [switch]$ShellLifecycleSmoke,
    [switch]$BackgroundSmoke,
    [switch]$AcknowledgeShellAttachment
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (($ShellRendererSmoke -or $ShellLifecycleSmoke -or $BackgroundSmoke) -and -not $AcknowledgeShellAttachment) {
    throw 'Shell-parent probes require separate approval and -AcknowledgeShellAttachment.'
}
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'tests\DesktopProjection.Controlled.Checks\DesktopProjection.Controlled.Checks.csproj'
Import-Module (Join-Path $PSScriptRoot 'WorkspaceChecks.psm1') -Force

function Remove-SmokeProfile {
    param([string]$ReportPath, [string]$TargetDirectory)
    $report = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json
    if ($report.result -ne 'pass' -or -not $report.browserExited) {
        throw 'Smoke did not finish with a verified browser shutdown.'
    }
    $profile = (Resolve-Path -LiteralPath $report.profileDirectory).Path
    $smokeRoot = Join-Path $TargetDirectory 'smoke'
    if (-not (Test-PathInDirectory -Path $profile -Directory $smokeRoot) -or
        (Split-Path -Leaf $profile) -ne 'profile' -or
        (Split-Path -Leaf (Split-Path -Parent $profile)) -notmatch '^[a-f0-9]{32}$') {
        throw 'The smoke report identifies an unexpected cleanup directory.'
    }
    $reparsePoints = @(Get-Item -LiteralPath $profile; Get-ChildItem -LiteralPath $profile -Recurse -Force) |
        Where-Object { $_.Attributes -band [System.IO.FileAttributes]::ReparsePoint }
    if (@($reparsePoints).Count) { throw 'The owned smoke profile contains a reparse point; cleanup requires review.' }
    Remove-Item -LiteralPath $profile -Recurse -Force
    Remove-Item -LiteralPath (Split-Path -Parent $profile)
}

Push-Location $root
try {
    & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --unit
    if ($LASTEXITCODE -ne 0) { throw 'Controlled policy/lifecycle checks failed.' }
    if ($RendererSmoke -or $PresentationSmoke -or $AnchoredSmoke -or $LifecycleSmoke -or $EarthSmoke -or $SharedSceneProbe -or $MaskedSceneProbe -or $PerDisplaySmoke -or $SpanSmoke -or $ShellRendererSmoke -or $ShellLifecycleSmoke -or $BackgroundSmoke) {
        $targetDirectory = & dotnet msbuild $project -nologo "-property:Configuration=$Configuration" -getProperty:TargetDir
        if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the checks output directory.' }
        $targetDirectory = [System.IO.Path]::GetFullPath(($targetDirectory -join '').Trim())
        $cases = @()
        if ($RendererSmoke) {
            foreach ($backend in @('PreviewWindow', 'DesktopOverlay')) {
                foreach ($interaction in @('Focused', 'Passive')) {
                    $cases += [pscustomobject]@{ Backend=$backend; Interaction=$interaction; WindowPolicy='Ordinary'; Suffix=''; Fault=$null }
                }
            }
        }
        if ($PresentationSmoke) {
            foreach ($interaction in @('Focused', 'Passive')) {
                $cases += [pscustomobject]@{ Backend='DesktopOverlay'; Interaction=$interaction; WindowPolicy='DesktopCompanion'; Suffix='-DesktopCompanion'; Fault=$null }
            }
        }
        if ($AnchoredSmoke) {
            foreach ($interaction in @('Focused', 'Passive')) {
                foreach ($fault in @($null, 'anchor-loss', 'shell-change')) {
                    $suffix = '-DesktopAnchoredExperimental'
                    if ($fault) { $suffix += "-$fault" }
                    $cases += [pscustomobject]@{ Backend='DesktopOverlay'; Interaction=$interaction; WindowPolicy='DesktopAnchoredExperimental'; Suffix=$suffix; Fault=$fault }
                }
            }
        }
        foreach ($case in $cases) {
            $backend = $case.Backend
            $interaction = $case.Interaction
            $smokeArguments = @('--renderer-smoke', $backend, $interaction, $case.WindowPolicy)
            if ($case.Fault) { $smokeArguments += $case.Fault }
            & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- @smokeArguments
            if ($LASTEXITCODE -ne 0) { throw "Off-screen renderer smoke failed: $backend / $interaction / $($case.WindowPolicy)." }
            $reportPath = Join-Path $targetDirectory "renderer-smoke-$backend-$interaction$($case.Suffix).json"
            Remove-SmokeProfile -ReportPath $reportPath -TargetDirectory $targetDirectory
        }
        $contentCases = @()
        $lifecycleCases = @('PowerSuspend', 'PowerResumeAutomatic', 'PowerResumeSuspend', 'SessionLock', 'SessionUnlock',
            'DisplayChange', 'SettingsChange', 'ShellChange', 'NavigationBlocked', 'NavigationFailed', 'RendererFailed', 'HostExit')
        if ($LifecycleSmoke) {
            $contentCases += $lifecycleCases
        }
        if ($EarthSmoke) { $contentCases += 'Earth' }
        foreach ($case in $contentCases) {
            & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --content-smoke $case
            if ($LASTEXITCODE -ne 0) { throw "Off-screen content smoke failed: $case. Its profile is retained for scoped review." }
            Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "content-smoke-$case.json") -TargetDirectory $targetDirectory
        }
        if ($ShellLifecycleSmoke) {
            foreach ($case in ($lifecycleCases + @('ParentGeometryChanged', 'ParentDetached'))) {
                & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --shell-lifecycle-smoke $case --acknowledge-shell-attachment
                if ($LASTEXITCODE -ne 0) { throw "Approved parent lifecycle smoke failed: $case. Inspect cleanup before retrying." }
                Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "content-smoke-$case-Parent.json") -TargetDirectory $targetDirectory
            }
        }
        if ($SharedSceneProbe) {
            & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --shared-scene-probe
            if ($LASTEXITCODE -ne 0) { throw 'Shared-scene probe failed; inspect its stage and cleanup before retrying.' }
            Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory 'shared-scene-probe.json') -TargetDirectory $targetDirectory
        }
        if ($MaskedSceneProbe) {
            & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --masked-scene-probe
            if ($LASTEXITCODE -ne 0) { throw 'Masked-scene probe failed; inspect its stage and cleanup before retrying.' }
            Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory 'masked-scene-probe.json') -TargetDirectory $targetDirectory
        }
        if ($PerDisplaySmoke) {
            & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --per-display-smoke
            if ($LASTEXITCODE -ne 0) { throw 'Controlled-host PerDisplay smoke failed; inspect its layer, renderer-window and cleanup report.' }
            Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory 'per-display-smoke.json') -TargetDirectory $targetDirectory
        }
        if ($SpanSmoke) {
            foreach ($interaction in @('Focused', 'Passive')) {
                & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --span-smoke $interaction
                if ($LASTEXITCODE -ne 0) { throw "Off-screen span smoke failed: $interaction." }
                Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "renderer-smoke-DesktopOverlay-$interaction-DesktopAnchoredExperimental-SpanDisplays.json") -TargetDirectory $targetDirectory
            }
        }
        if ($ShellRendererSmoke) {
            foreach ($span in @($false, $true)) {
                $arguments = @('--shell-renderer-smoke')
                if ($span) { $arguments += '--span-displays' }
                $arguments += '--acknowledge-shell-attachment'
                & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- @arguments
                if ($LASTEXITCODE -ne 0) { throw 'The approved off-screen parented renderer check failed.' }
                $suffix = if ($span) { '-SpanDisplays' } else { '' }
                Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "renderer-smoke-WorkerWExperimental-Focused$suffix.json") -TargetDirectory $targetDirectory
            }
        }
        if ($BackgroundSmoke) {
            foreach ($span in @($false, $true)) {
                $arguments = @('--background-renderer-smoke')
                if ($span) { $arguments += '--span-displays' }
                $arguments += '--acknowledge-shell-attachment'
                & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- @arguments
                if ($LASTEXITCODE -ne 0) { throw 'Prepared-background renderer check failed; no setup request was sent.' }
                $suffix = if ($span) { '-SpanDisplays' } else { '' }
                Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "renderer-smoke-WorkerWExperimental-Passive$suffix-BehindIcons.json") -TargetDirectory $targetDirectory
            }
            foreach ($case in ($lifecycleCases + @('ParentGeometryChanged', 'ParentDetached', 'BackgroundPromoted', 'BackgroundEnabled'))) {
                & dotnet run --project $project --configuration $Configuration --no-build --no-restore -- --background-lifecycle-smoke $case --acknowledge-shell-attachment
                if ($LASTEXITCODE -ne 0) { throw "Prepared-background lifecycle check failed: $case." }
                Remove-SmokeProfile -ReportPath (Join-Path $targetDirectory "content-smoke-$case-Parent-BehindIcons.json") -TargetDirectory $targetDirectory
            }
        }
    }
}
finally { Pop-Location }
