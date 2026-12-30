#requires -Version 7.0
[CmdletBinding()]
param([switch]$RequireClean)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $root 'artifacts\build'
Import-Module (Join-Path $PSScriptRoot 'WorkspaceChecks.psm1') -Force

$solution = Get-Content -LiteralPath (Join-Path $root 'DesktopProjection.sln') -Raw
$projects = @([regex]::Matches($solution, '"([^"]+\.csproj)"') | ForEach-Object { $_.Groups[1].Value })
$expected = @('prototypes\DesktopProjection.Controlled\DesktopProjection.Controlled.csproj',
    'tests\DesktopProjection.Controlled.Checks\DesktopProjection.Controlled.Checks.csproj')
if (Compare-Object $expected $projects) { throw 'Expected only the controlled host and its checks.' }
foreach ($path in $projects) {
    $project = Get-Item -LiteralPath (Join-Path $root $path)
    $null = Get-Item -LiteralPath (Join-Path $project.DirectoryName 'packages.lock.json')
}

$catalog = Get-Item -LiteralPath (Join-Path $root 'ClaudeProjects\desktop-projection\DOCS-INDEX.md')
function Get-SourceItems([string]$Directory) {
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($item.FullName -eq $build -or $item.Name -eq '.git') { continue }
        $item
        if ($item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Get-SourceItems $item.FullName
        }
    }
}

$documents = @()
$listed = @()
foreach ($item in Get-SourceItems $root) {
    if ($RequireClean -and ($item.Name -in @('bin', 'obj', 'publish', 'node_modules', '__pycache__', '.vs', '.pytest_cache', 'WebView2Data') -or
        $item.Extension -in @('.WebView2', '.log', '.suo', '.user', '.pyc') -or
        (Split-Path -Parent $item.FullName) -eq (Split-Path -Parent $build))) {
        throw "Unexpected generated output: $($item.FullName)"
    }
    if ($item.Extension -in @('.ps1', '.psm1')) {
        $tokens = $errors = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile($item.FullName, [ref]$tokens, [ref]$errors)
        if ($errors.Count) { throw ($errors | Out-String) }
    }
    if ($item.Extension -ne '.md') { continue }
    $documents += $item.FullName
    $content = Get-Content -LiteralPath $item.FullName -Raw
    foreach ($link in [regex]::Matches($content, '\[[^\]]+\]\(([^)]+)\)')) {
        $target = $link.Groups[1].Value
        if ($target.Contains('\')) { throw "Use forward slashes in Markdown links in $($item.Name): $target" }
        if ($target -match '^(#|[a-zA-Z][a-zA-Z0-9+.-]*:)') { continue }
        $path = [IO.Path]::GetFullPath((Join-Path $item.DirectoryName ($target -split '[?#]')[0]))
        if (-not (Test-PathInDirectory $path $root) -or -not (Test-Path -LiteralPath $path)) {
            throw "Broken or external local link in $($item.Name): $target"
        }
        if ($item.FullName -eq $catalog.FullName) { $listed += $path }
    }
}
if (Compare-Object $documents $listed) { throw 'Update the document catalog to cover each document exactly once.' }
Write-Output "Verified $($projects.Count) projects, script syntax, $($documents.Count) documents and their local links."
