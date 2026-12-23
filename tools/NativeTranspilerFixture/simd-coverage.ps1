# Classifies every AutoSIMD.Enabled fixture job by the engine that emitted its C++.
# Usage: powershell -File tools/NativeTranspilerFixture/simd-coverage.ps1 [-Configuration Release]
param([string]$Configuration = 'Debug')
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
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs'
foreach ($source in $sources) {
    $text = [System.IO.File]::ReadAllText($source.FullName)
    $pattern = '\[NativeTranspile\((?<attr>[^\]]*)\)\](?:\s|//[^\n]*\r?\n)*(?:(?:public|internal|sealed|partial|unsafe|readonly)\s+)*struct\s+(?<name>\w+)'
    foreach ($match in [regex]::Matches($text, $pattern)) {
        if ($match.Groups['attr'].Value -match 'AutoSIMD\s*=\s*AutoSIMD\.Enabled') {
            $enabled.Add($match.Groups['name'].Value)
        }
    }
}

$jobs = Get-ChildItem -LiteralPath $generated.FullName -File -Filter 'SharpNative_Job_*.cpp'
$vectorized = New-Object System.Collections.Generic.List[string]
$scalar = New-Object System.Collections.Generic.List[string]
$untracked = New-Object System.Collections.Generic.List[string]
foreach ($name in $enabled) {
    $file = $jobs | Where-Object { $_.Name.EndsWith("_${name}_Execute.cpp") } | Select-Object -First 1
    if ($null -eq $file) { $untracked.Add($name); continue }
    $text = [System.IO.File]::ReadAllText($file.FullName)
    if ($text.Contains('// AutoSIMD: vectorized')) { $vectorized.Add($name) }
    else { $scalar.Add($name) }
}

$staticVectorized = 0
$staticScalar = 0
$staticNotApplicable = 0
$staticNames = New-Object System.Collections.Generic.List[string]
foreach ($source in $sources) {
    $text = [System.IO.File]::ReadAllText($source.FullName)
    $pattern = '\[NativeTranspile\((?<attr>[^\]]*)\)\]\s*public\s+static\s+[^;{]*?\b(?<name>\w+)\s*\('
    foreach ($match in [regex]::Matches($text, $pattern)) {
        if ($match.Groups['attr'].Value -notmatch 'AutoSIMD\s*=\s*AutoSIMD\.Enabled') { continue }
        $name = $match.Groups['name'].Value
        $file = Get-ChildItem -LiteralPath $generated.FullName -File -Filter "*_$name.cpp" | Select-Object -First 1
        if ($null -eq $file) { continue }
        $code = [System.IO.File]::ReadAllText($file.FullName)
        if ($code.Contains('// AutoSIMD: vectorized')) { $staticVectorized++; $staticNames.Add("$name (vectorized)") }
        elseif ($code.Contains('// AutoSIMD: not applicable:')) { $staticNotApplicable++; $staticNames.Add("$name (not applicable)") }
        else { $staticScalar++; $staticNames.Add("$name (scalar)") }
    }
}

Write-Output "AutoSIMD engine coverage ($($generated.Name)) - $Configuration build"
Write-Output "  AutoSIMD.Enabled job structs: $($enabled.Count)"
Write-Output "    vectorized: $($vectorized.Count)"
Write-Output "    scalar fallback: $($scalar.Count)"
if ($untracked.Count -gt 0) { Write-Output "    files not found: $($untracked.Count) ($($untracked -join ', '))" }
Write-Output "  Vectorized jobs: $($vectorized -join ', ')"
Write-Output "  Scalar jobs: $($scalar -join ', ')"
Write-Output "  AutoSIMD.Enabled static methods: vectorized $staticVectorized; scalar $staticScalar; not applicable $staticNotApplicable"
Write-Output "    $($staticNames -join ', ')"
