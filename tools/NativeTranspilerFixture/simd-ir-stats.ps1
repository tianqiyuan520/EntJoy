# Summarizes AutoSIMD adoption and scalar-fallback reasons in the latest fixture generated C++.
# Usage: powershell -File tools/NativeTranspilerFixture/simd-ir-stats.ps1 [-Configuration Debug]
param([string]$Configuration = 'Debug', [switch]$CheckBaseline)
$ErrorActionPreference = 'Stop'
$objRoot = Join-Path $PSScriptRoot "obj\$Configuration\net8.0"
if (-not (Test-Path -LiteralPath $objRoot)) {
    Write-Output "No fixture build output at $objRoot. Build tools/NativeTranspilerFixture first."
    exit 1
}
$generated = Get-ChildItem -LiteralPath $objRoot -Directory -Filter 'n*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($null -eq $generated) {
    Write-Output "No generated output directory below $objRoot."
    exit 1
}

$enabled = New-Object System.Collections.Generic.List[string]
foreach ($source in (Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs')) {
    $text = [System.IO.File]::ReadAllText($source.FullName)
    $pattern = '\[NativeTranspile\((?<attr>[^\]]*)\)\](?:\s|//[^\n]*\r?\n)*(?:(?:public|internal|sealed|partial|unsafe|readonly)\s+)*struct\s+(?<name>\w+)'
    foreach ($match in [regex]::Matches($text, $pattern)) {
        if ($match.Groups['attr'].Value -match 'AutoSIMD\s*=\s*AutoSIMD\.Enabled') {
            $enabled.Add($match.Groups['name'].Value)
        }
    }
}

$files = Get-ChildItem -LiteralPath $generated.FullName -File -Filter 'SharpNative_Job_*.cpp'
$vectorized = 0
$scalar = New-Object System.Collections.Generic.List[string]
$fallbackReasons = @{}
$other = 0
$fallbackPrefix = '// AutoSIMD: scalar fallback: '
foreach ($file in $files) {
    $text = [System.IO.File]::ReadAllText($file.FullName)
    $name = $null
    foreach ($candidate in $enabled) {
        if ($file.Name.EndsWith("_${candidate}_Execute.cpp")) { $name = $candidate; break }
    }
    if ($null -eq $name) { $other++; continue }
    if ($text.Contains('// AutoSIMD: vectorized')) { $vectorized++; continue }
    $scalar.Add($name)
    $index = $text.IndexOf($fallbackPrefix)
    $reason = if ($index -ge 0) {
        (($text.Substring($index) -split "`n" | Select-Object -First 1).Trim()).Substring($fallbackPrefix.Length).Trim()
    } else { 'no annotated fallback reason' }
    if ($fallbackReasons.ContainsKey($reason)) { $fallbackReasons[$reason]++ } else { $fallbackReasons[$reason] = 1 }
}

$total = $enabled.Count
$rate = if ($total -gt 0) { [math]::Round(100.0 * $vectorized / $total, 1) } else { 0 }
Write-Output "AutoSIMD vectorization stats ($($generated.Name)) - $Configuration build"
Write-Output ("  AutoSIMD.Enabled jobs: {0}; vectorized: {1} ({2}%); scalar fallback: {3}" -f $total, $vectorized, $rate, $scalar.Count)
Write-Output ("  scalar jobs: {0}" -f ($scalar -join ', '))
Write-Output ("  non-AutoSIMD job files: {0}; total job files: {1}" -f $other, $files.Count)
if ($fallbackReasons.Count -gt 0) {
    Write-Output "  scalar fallback reasons:"
    $fallbackReasons.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { Write-Output ("    {0} x {1}" -f $_.Value, $_.Key) }
}

if ($CheckBaseline) {
    $expectedScalar = @(
        'AutoSimdAliasLocalJob',
        'AutoSimdChunkMaskedDivisionJob',
        'AutoSimdLongFieldJob',
        'AutoSimdLongLocalJob',
        'AutoSimdMixedAddJob',
        'AutoSimdMixedCompareJob',
        'AutoSimdMixedDivideJob',
        'AutoSimdMixedRemainderJob',
        'AutoSimdOverlapWriteJob',
        'AutoSimdScalarFallbackJob',
        'AutoSimdUniformLeftRemainderJob',
        'NativeReferenceAutoSimdReadJob'
    )
    $unexpected = @($scalar | Where-Object { $expectedScalar -notcontains $_ } | Sort-Object)
    if ($vectorized -lt 194 -or $unexpected.Count -gt 0) {
        Write-Output ("FAIL: AutoSIMD coverage regression: vectorized={0} (expected >= 194), unexpected scalar jobs: {1}" -f $vectorized, ($unexpected -join ', '))
        exit 1
    }
    Write-Output "PASS: AutoSIMD coverage baseline holds (vectorized >= 194, no unexpected scalar fallbacks)."
}
