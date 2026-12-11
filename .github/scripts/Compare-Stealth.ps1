#Requires -Version 7.0
<#
.SYNOPSIS
Compares a stealth run's stealth.json with the previous run's and reports every page that passed before and fails now.

.DESCRIPTION
A page that is unreadable or skipped on either side is not a regression: it says the page changed or the site was
busy, not that stealth degraded. Without a previous file there is nothing to compare, which is not a failure.
Exits 1 when at least one page regressed, otherwise 0.

.PARAMETER Current
Path to the stealth.json of this run.

.PARAMETER Previous
Path to the stealth.json of the previous run; may be missing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Current,

    [string] $Previous
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-Verdict([string] $Path) {
    $verdicts = @{}
    foreach ($backend in (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json).backends) {
        foreach ($page in $backend.pages) {
            $verdicts["$($backend.name)/$($page.id)"] = [string] $page.verdict
        }
    }

    $verdicts
}

if (-not $Previous -or -not (Test-Path -LiteralPath $Previous)) {
    Write-Output 'No previous stealth results to compare with.'
    exit 0
}

$now = Get-Verdict $Current
$before = Get-Verdict $Previous
$regressions = @(
    foreach ($key in ($now.Keys | Sort-Object)) {
        if ($before[$key] -eq 'pass' -and $now[$key] -eq 'fail') { $key }
    }
)

foreach ($key in $regressions) {
    Write-Output "::error title=Stealth regression::$key passed in the previous run and fails now."
}

$summary = $env:GITHUB_STEP_SUMMARY
if ($summary) {
    $line = if ($regressions.Count -gt 0) { "Regressions since the previous run: $($regressions -join ', ')." } else { 'No pass-to-fail regression since the previous run.' }
    Add-Content -LiteralPath $summary -Value "`n$line"
}

Write-Output "$($regressions.Count) regression(s) against the previous run."
exit ($regressions.Count -gt 0 ? 1 : 0)
