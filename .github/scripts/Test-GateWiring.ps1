# Gate wiring self-check.
#
# Two invariants that a hand-maintained gate list silently loses:
#   1. every job listed in `needs:` of the release gate is actually asserted
#      (either by name, or by the generic "all needs succeeded" rule);
#   2. the relationship allocation gate only asserts sizes the baseline covers,
#      and any workflow that enables the extended relationship run has its size covered.
#
# Run from anywhere:  pwsh -File tools/gate-run/Test-GateWiring.ps1
# Exit code 0 = wired, 1 = wiring drift (each problem printed).

param([string]$Root = (Join-Path $PSScriptRoot '../..'))

$ErrorActionPreference = 'Stop'
$failures = New-Object System.Collections.Generic.List[string]

function Read-Text([string]$path) { Get-Content -LiteralPath $path -Raw -Encoding utf8 }

# ---- 1. release gate asserts everything it needs -------------------------

function Get-JobBlock([string]$workflowText, [string]$jobName)
{
    $lines = $workflowText -split "`r?`n"
    $start = -1
    for ($i = 0; $i -lt $lines.Length; $i++)
    {
        if ($lines[$i] -match ("^  " + [regex]::Escape($jobName) + ":\s*$")) { $start = $i; break }
    }
    if ($start -lt 0) { return $null }
    $block = New-Object System.Collections.Generic.List[string]
    for ($i = $start; $i -lt $lines.Length; $i++)
    {
        if ($i -gt $start -and $lines[$i] -match '^  [A-Za-z0-9_-]+:\s*$') { break }
        $block.Add($lines[$i])
    }
    return ($block -join "`n")
}

$ciPath = Join-Path $Root '.github/workflows/jobsystem-ci.yml'
$ciText = Read-Text $ciPath
$gate = Get-JobBlock $ciText 'release-gate'
if ($null -eq $gate) { $failures.Add("release-gate job not found in $ciPath") }
else
{
    $needsMatch = [regex]::Match($gate, '(?m)^\s+needs:\s*\[([^\]]*)\]')
    if (-not $needsMatch.Success) { $failures.Add('release-gate has no needs: list') }
    else
    {
        # The generic assertion is marked in the workflow (`gate-wiring: asserts-all-needs`)
        # and must actually read every need and fail the step on a bad result.
        $generic = $gate -match 'gate-wiring:\s*asserts-all-needs' -and
            $gate -match 'toJSON\(needs\)' -and
            $gate -match 'jq\s+-e'
        $needs = $needsMatch.Groups[1].Value -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        foreach ($job in $needs)
        {
            if ($generic) { continue }
            if ($gate -notmatch ('needs\.' + [regex]::Escape($job) + '\.result'))
            {
                $failures.Add("release-gate needs '$job' but never asserts its result")
            }
        }
    }
}

# ---- 2. relationship allocation matrix is covered -------------------------

$baselinePath = Join-Path $Root '.github/scripts/relationship-alloc-baseline.json'
$runnerPath = Join-Path $Root '.github/scripts/Invoke-RelationshipChecks.ps1'
$baseline = (Read-Text $baselinePath) | ConvertFrom-Json
$covered = @($baseline.cases.PSObject.Properties.Name |
    Where-Object { $_ -match '^[a-z-]+@(\d+)$' } |
    ForEach-Object { [int]$Matches[1] } |
    Sort-Object -Unique)

$runner = Read-Text $runnerPath
$benchPattern = @'
mode\s*=\s*'bench';\s*size\s*=\s*\$\(if\s*\(\$Extended\)\s*\{\s*(\d+)\s*\}\s*else\s*\{\s*(\d+)\s*\}\)
'@
$benchSizes = [regex]::Match($runner, $benchPattern)
if (-not $benchSizes.Success)
{
    $failures.Add('cannot read the bench size matrix from Invoke-RelationshipChecks.ps1')
}
else
{
    $standardSize = [int]$benchSizes.Groups[2].Value
    $extendedSize = [int]$benchSizes.Groups[1].Value
    if ($covered -notcontains $standardSize)
    {
        $failures.Add("allocation baseline does not cover the default bench size $standardSize")
    }

    $enablesExtended = $false
    foreach ($wf in Get-ChildItem -LiteralPath (Join-Path $Root '.github/workflows') -Filter *.yml)
    {
        if ((Read-Text $wf.FullName) -match '(?m)^\s+relationship-extended:\s*true\s*$') { $enablesExtended = $true }
    }
    if ($enablesExtended -and $covered -notcontains $extendedSize)
    {
        $failures.Add("a workflow enables the extended relationship run but the baseline does not cover bench size $extendedSize; " +
            "record it with: .github/scripts/Invoke-RelationshipChecks.ps1 -Backend native -Rebaseline")
    }
}

# ---- report --------------------------------------------------------------

if ($failures.Count -eq 0)
{
    Write-Host 'PASS gate wiring: every needed release check is asserted; allocation baseline covers the requested matrix.'
    exit 0
}
foreach ($failure in $failures) { Write-Host "FAIL $failure" }
exit 1
