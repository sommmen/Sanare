#Requires -Version 7.0
<#
.SYNOPSIS
Compares a stealth run's stealth.json with the previous run's and reports every page that passed before and fails now.

.DESCRIPTION
A page that is unreadable or skipped on either side is not a regression: it says the page changed or the site was
busy, not that stealth degraded. Without a previous file there is nothing to compare, which is not a failure.
A backend that had a passing page in the previous run but ran no page now (it could not launch or was skipped) also counts as a regression.
An unreadable previous file is reported as a warning and treated as nothing to compare with.
Exits 1 when at least one page or backend regressed, otherwise 0.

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
    $ran = @{}
    foreach ($backend in (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json).backends) {
        $ran[[string] $backend.name] = @($backend.pages).Count -gt 0
        foreach ($page in $backend.pages) {
            $verdicts["$($backend.name)/$($page.id)"] = [string] $page.verdict
        }
    }

    [pscustomobject] @{ Verdicts = $verdicts; Ran = $ran }
}

if (-not $Previous -or -not (Test-Path -LiteralPath $Previous)) {
    Write-Output 'No previous stealth results to compare with.'
    exit 0
}

$now = Get-Verdict $Current
try {
    $before = Get-Verdict $Previous
}
catch {
    Write-Output "::warning title=Stealth comparison::The previous stealth results could not be read, so there is nothing to compare with: $($_.Exception.Message)"
    exit 0
}

$pageRegressions = @(
    foreach ($key in ($now.Verdicts.Keys | Sort-Object)) {
        if ($before.Verdicts[$key] -eq 'pass' -and $now.Verdicts[$key] -eq 'fail') { $key }
    }
)
$backendRegressions = @(
    foreach ($name in ($before.Ran.Keys | Sort-Object)) {
        $passedBefore = $before.Verdicts.Keys | Where-Object { $_.StartsWith("$name/", [StringComparison]::Ordinal) -and $before.Verdicts[$_] -eq 'pass' }
        if ($passedBefore -and -not $now.Ran[$name]) { $name }
    }
)
$regressions = @($pageRegressions + $backendRegressions)

foreach ($key in $pageRegressions) {
    Write-Output "::error title=Stealth regression::$key passed in the previous run and fails now."
}

foreach ($name in $backendRegressions) {
    Write-Output "::error title=Stealth regression::$name passed in the previous run and did not run now (could not launch or was skipped)."
}

$summary = $env:GITHUB_STEP_SUMMARY
if ($summary) {
    $line = if ($regressions.Count -gt 0) { "Regressions since the previous run: $($regressions -join ', ')." } else { 'No pass-to-fail regression since the previous run.' }
    Add-Content -LiteralPath $summary -Value "`n$line"
}

Write-Output "$($regressions.Count) regression(s) against the previous run."
exit ($regressions.Count -gt 0 ? 1 : 0)
