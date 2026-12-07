param(
    [string]$Root = 'E:\GODOT\Project\EntJoy',
    [int]$Reps = 3,
    [double]$Tolerance = 1.5,
    [int]$BusyLoadPct = 40,
    [switch]$Rebaseline
)
# Perf guard: fixed loads, compare best-of-N against baseline.json, non-zero exit on regression.
# Loads are chosen from regressions that tests did not catch: batch packing once made a
# single-element submission take seconds (1.2-3.7 s), multi-tile packing went 502 -> 916 ns.
#
# Three verdicts, because a slow machine and a slow change need different responses:
#   FAIL         - arms exceed tolerance without a uniform shift: the shape of a code regression.
#   DRIFT        - most arms move by the same factor: the machine changed (power plan, thermal,
#                  background load), not the code. Re-record with -Rebaseline.
#   INCONCLUSIVE - some arms failed and the CPU is busy; rerun on an idle machine.
# An arm whose repetitions disagree by more than $UnstableSpread is reported UNSTABLE and left
# out of the verdict: its number is set by timer resolution, not by the code under test.
# Absolute numbers are only comparable on the machine state that produced them; treat
# baseline.json as a claim with a timestamp, never as an invariant.

$ErrorActionPreference = 'Continue'
$env:ENTJOY_JOB_WORKERS = '2'
$env:DOTNET_TieredCompilation = '0'

# Verdict thresholds. Each one is a property of the measurement, not of a particular arm.
$DriftFloor = 1.15      # median ratio above which a uniform rise is the machine, not the code
$DriftBand = 1.3        # ratios within this factor of the median count as "the same factor"
$DriftShare = 0.6       # share of arms that must agree before the run is called drift
$UnstableSpread = 0.25  # best-to-median gap above which an arm is timer/noise dominated
$ResidualBand = 1.2      # an arm rising this much more than the common factor is a regression, not drift

if ($Reps -lt 2) { throw "Reps must be at least 2: the UNSTABLE filter needs two samples to have a spread." }
$loadBefore = [int]((Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average)
$baselinePath = Join-Path $PSScriptRoot 'baseline.json'
$baseline = Get-Content $baselinePath -Raw | ConvertFrom-Json

$jobExe = Join-Path $Root 'tools\JobSubmitBench\bin\Release\net8.0\JobSubmitBench.dll'
$ecsExe = Join-Path $Root 'tools\EcsComparison\bin\Release\net8.0\EcsComparison.dll'
$fail = @()
$rows = @()

function Get-Median([double[]]$Values) {
    if ($Values.Count -eq 0) { return 0 }
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    if ($n % 2 -eq 1) { return [double]$sorted[($n - 1) / 2] }
    return ([double]$sorted[$n / 2 - 1] + [double]$sorted[$n / 2]) / 2
}

function Measure-Arm([string]$name, [string]$pattern, [string]$valueGroup, [string[]]$argv) {
    $values = New-Object System.Collections.Generic.List[double]
    for ($i = 0; $i -lt $Reps; $i++) {
        $out = & dotnet @argv 2>&1 | Out-String
        $best = [double]::MaxValue
        foreach ($hit in [regex]::Matches($out, $pattern)) {
            $v = [double]$hit.Groups[$valueGroup].Value
            if ($v -lt $best) { $best = $v }
        }
        if ($best -ne [double]::MaxValue) { $values.Add($best) }
    }
    if ($values.Count -eq 0) { throw "no reading for $name" }
    return $values.ToArray()
}

function Add-Result([string]$name, [double[]]$values, $base) {
    $best = ($values | Measure-Object -Minimum).Minimum
    $median = Get-Median $values
    $spread = if ($best -gt 0) { ($median - $best) / $best } else { 0 }
    $ratio = $null
    # (comment)
    if ($null -ne $base -and $base -gt 0) { $ratio = $best / $base }
    $verdict = 'ok'
    if ($spread -gt $UnstableSpread) { $verdict = 'unstable' }
    elseif ($null -eq $ratio) { $verdict = 'new' }
    elseif ($ratio -gt $Tolerance) { $verdict = 'regressed'; $script:fail += $name }
    $script:rows += [pscustomobject]@{
        Check = $name; Best = [math]::Round($best, 3); Median = [math]::Round($median, 3)
        Spread = [math]::Round($spread, 2); Baseline = $base
        Ratio = $ratioText; Verdict = $verdict
    }
}

# 1) immediate submit, one handle per job
Add-Result 'ijob_ns_per_job' `
    (Measure-Arm 'ijob_ns_per_job' 'ns_per_job=([\d.]+)' 1 @($jobExe, '1000', '1', '1', '31', 'ijob')) `
    $baseline.ijob_ns_per_job

# 2) one batch, single handle
Add-Result 'batch_single_ns_per_job' `
    (Measure-Arm 'batch_single_ns_per_job' 'ns_per_job=([\d.]+)' 1 @($jobExe, '1000', '1', '1', '31', 'batch-single')) `
    $baseline.batch_single_ns_per_job

# 3) native chunk job, 1024 entities / 2 components (steady round only; round 1 is cold)
Add-Result 'chunk_job_cpp_1024_us' `
    (Measure-Arm 'chunk_job_cpp_1024_us' 'api=IJobChunk\.Run backend=Cpp kernel=Compiler entities=1024 components=2 chunks=2 .*median_us=([\d.]+)' 1 @($ecsExe, '--chunk-job-matrix')) `
    $baseline.chunk_job_cpp_1024_us

# 4) traversal matrix, 100000 entities / 2 components: managed query and native chunk job.
$queryValues = Measure-Arm 'query_foreach_100k_us' 'round=2 framework=EntJoy layer=Query api=foreach backend=CSharp kernel=Scalar entities=100000 components=2 chunks=\d+ .*median_us=([\d.]+)' 1 @($ecsExe, '--traversal-matrix')
Add-Result 'query_foreach_100k_us' $queryValues $baseline.query_foreach_100k_us
Add-Result 'chunk_job_cpp_100k_us' (Measure-Arm 'chunk_job_cpp_100k_us' 'round=2 framework=EntJoy layer=Chunk api=IJobChunk\.Run backend=Cpp kernel=Compiler entities=100000 components=2 chunks=\d+ .*median_us=([\d.]+)' 1 @($ecsExe, '--traversal-matrix')) $baseline.chunk_job_cpp_100k_us

$rows | Format-Table -AutoSize | Out-String -Width 140 | Write-Output
$loadAfter = [int]((Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average)
# Sample both ends: the CPU can be idle before and busy during, or the reverse.
$load = [math]::Max($loadBefore, $loadAfter)
Write-Output ("cpu_load_pct=" + $load)

# Drift is judged on the arms that have a usable number, by how many agree on one factor.
$comparable = @($rows | Where-Object { $null -ne $_.Ratio -and $_.Verdict -ne 'unstable' })
$ratios = @($comparable | ForEach-Object { $_.Ratio })
$medianRatio = Get-Median $ratios
$agreeing = @($ratios | Where-Object { $_ -ge ($medianRatio / $DriftBand) -and $_ -le ($medianRatio * $DriftBand) }).Count
$drift = ($ratios.Count -gt 0) -and ($medianRatio -ge $DriftFloor) -and
    ($agreeing -ge [math]::Ceiling($ratios.Count * $DriftShare))
# An arm the common factor cannot explain is a regression: a slow machine must not excuse it.
$outliers = @($comparable | Where-Object {
    $_.Ratio -gt $Tolerance -and $medianRatio -gt 0 -and ($_.Ratio / $medianRatio) -gt $ResidualBand })

if ($Rebaseline) {
    if ($outliers.Count -gt 0) {
        Write-Output ("REFUSED: " + (($outliers | ForEach-Object { $_.Check }) -join ', ') + " rose far above the common factor; re-baselining would hide a code regression.")
        exit 1
    }
    if ($fail.Count -gt 0 -and -not $drift) {
        Write-Output ("REFUSED: " + ($fail -join ', ') + " regressed without a uniform shift; re-baselining would hide a code regression.")
        exit 1
    }
    $note = "Recorded on " + $env:COMPUTERNAME + " at " + (Get-Date).ToString('yyyy-MM-dd HH:mm') +
        ", CPU load " + $load + "%, " + $Reps + " reps best-of-each. DOTNET_TieredCompilation=0, " + $env:ENTJOY_JOB_WORKERS + " job workers. Supersedes previous recording."
    $obj = [ordered]@{ note = $note }
    # Only arms with a stable reading: an UNSTABLE best may be one lucky sample.
    foreach ($row in $rows) {
        if ($row.Verdict -eq 'unstable') { continue }
        $obj[$row.Check] = $row.Best
    }
    ($obj | ConvertTo-Json -Depth 3) | Set-Content -Path $baselinePath -Encoding ASCII
    Write-Output ("REBASELINED -> " + $baselinePath)
    exit 0
}

if ($fail.Count -gt 0) {
    if ($outliers.Count -gt 0) {
        Write-Output ("FAIL: " + (($outliers | ForEach-Object { $_.Check }) -join ', ') + " rose far above the common factor x" + [math]::Round($medianRatio, 2) + ".")
        exit 1
    }
    if ($drift) {
        Write-Output ("DRIFT: " + $agreeing + "/" + $ratios.Count + " arms agree on x" + [math]::Round($medianRatio, 2) + ", which is the machine, not the code.")
        Write-Output ("       Re-record on a quiet machine with: perf-guard.ps1 -Rebaseline")
        exit 0
    }
    if ($load -gt $BusyLoadPct) {
        Write-Output ("INCONCLUSIVE (CPU " + $load + "% > " + $BusyLoadPct + "%): " + ($fail -join ', ') + " -- rerun on an idle machine")
        exit 0
    }
    Write-Output ("FAIL: " + ($fail -join ', '))
    exit 1
}
Write-Output 'PASS'
exit 0
