# JobConfigPrecedence contract gate (CI, invoked by .github/workflows/jobsystem-ci.yml windows-test).
#
# Verifies the JobConfig precedence contract documented in docs/public/Gates-and-Flags.md:
#   - preset: JobConfig fields are written as native settings.
#   - override: NativeSettings entries override the preset.
#   - default: process environment variables are NOT adopted when the preset/default does not write them.
#
# Requires NativeDll.dll. Build tools/NativeDllCore first, or pass -NativeDllPath:
#   cmake -S tools/NativeDllCore -B tools/NativeDllCore/build -A x64
#   cmake --build tools/NativeDllCore/build --config Release
#
# ASCII only on purpose: Windows PowerShell 5.1 reads non-BOM UTF-8 as ANSI.
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$NativeDllPath = ''
)

$ErrorActionPreference = 'Continue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($NativeDllPath)) {
    $NativeDllPath = Join-Path $root 'tools\NativeDllCore\build\Release\NativeDll.dll'
}
if (-not (Test-Path -LiteralPath $NativeDllPath)) {
    Write-Host "FAIL: NativeDll.dll not found at $NativeDllPath"
    Write-Host 'Build tools/NativeDllCore first, or pass -NativeDllPath <path>.'
    exit 1
}
$NativeDllPath = (Resolve-Path -LiteralPath $NativeDllPath).Path
$proj = Join-Path $PSScriptRoot 'JobConfigPrecedence.csproj'
$out = Join-Path ([IO.Path]::GetTempPath()) ('entjoy-jobconfig-' + [Guid]::NewGuid().ToString('N'))

& dotnet build $proj -c $Configuration -o $out "-p:EntJoyNativeDllPath=$NativeDllPath" --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "FAIL: JobConfigPrecedence build failed with exit $LASTEXITCODE"
    exit $LASTEXITCODE
}

$dll = Join-Path $out 'JobConfigPrecedence.dll'
$failures = @()
foreach ($mode in 'preset', 'override', 'default') {
    & dotnet $dll $mode
    if ($LASTEXITCODE -ne 0) { $failures += "$mode(exit=$LASTEXITCODE)" }
}
Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction SilentlyContinue

if ($failures.Count -gt 0) {
    Write-Host "FAIL: JobConfigPrecedence modes failed: $($failures -join ', ')"
    exit 1
}
Write-Host 'PASS: JobConfigPrecedence (preset/override/default)'
exit 0
