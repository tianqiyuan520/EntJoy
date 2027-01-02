# EntJoySample smoke gate (CI framework-test Release legs; also runnable locally).
#
# Builds and runs the currently runnable managed sample entry:
#   26 MultiComponentBatchSample.
# The sample must stay runnable and produce the expected output.
#
# ASCII only on purpose: Windows PowerShell 5.1 reads non-BOM UTF-8 as ANSI.
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputRoot = ''
)

$ErrorActionPreference = 'Continue'
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path ([IO.Path]::GetTempPath()) ('entjoy-sample-' + [Guid]::NewGuid().ToString('N'))
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$proj = Join-Path $PSScriptRoot 'EntJoySample.csproj'
$entries = @(
    @{ Name = 'tuple-batch'; Expected = @('Get: position=10', 'Query projection: rows=2 skipped=1') }
)
$failures = @()

Push-Location -LiteralPath $root
try {
    foreach ($e in $entries) {
        $dir = Join-Path $OutputRoot ($e.Name + '-' + $Configuration)
        Write-Host ('::group::sample ' + $e.Name + ' (' + $Configuration + ')')
        & dotnet build $proj -c $Configuration -p:EnableNativeCompile=false -o $dir --nologo
        if ($LASTEXITCODE -ne 0) {
            $failures += ($e.Name + '(build exit=' + $LASTEXITCODE + ')')
            Write-Host '::endgroup::'
            continue
        }
        $sampleOutput = & dotnet (Join-Path $dir 'EntJoySample.dll') 2>&1 | Out-String
        $sampleExit = $LASTEXITCODE
        Write-Host $sampleOutput
        if ($sampleExit -ne 0) { $failures += ($e.Name + '(run exit=' + $sampleExit + ')') }
        foreach ($expectedLine in $e.Expected) {
            if (-not $sampleOutput.Contains($expectedLine)) { $failures += ($e.Name + '(missing "' + $expectedLine + '")') }
        }
        Write-Host '::endgroup::'
    }
}
finally {
    Pop-Location
}

if ($failures.Count -gt 0) {
    Write-Host ('FAIL sample smoke: ' + ($failures -join ', '))
    exit 1
}
Write-Host ('PASS sample smoke: ' + (($entries | ForEach-Object { $_.Name }) -join ', ') + ' (' + $Configuration + ')')
exit 0
