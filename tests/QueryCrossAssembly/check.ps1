# Cross-assembly query surface check (CI, invoked by .github/workflows/jobsystem-ci.yml framework-test).
#
# The consumer assembly references EntJoy.ECS and builds query selections through the public
# Query/QueryChunks APIs. The check asserts that QuerySelection<T...> / ChunkEnumerable<T...>
# stay canonical in EntJoy.ECS instead of being re-generated into the consumer assembly.
#
# ASCII only on purpose: Windows PowerShell 5.1 reads non-BOM UTF-8 as ANSI.
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Continue'
$proj = Join-Path $PSScriptRoot 'App\App.csproj'
$out = Join-Path ([IO.Path]::GetTempPath()) ('entjoy-crossasm-' + [Guid]::NewGuid().ToString('N'))

& dotnet build $proj -c $Configuration -o $out --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "FAIL: QueryCrossAssembly build failed with exit $LASTEXITCODE"
    exit $LASTEXITCODE
}

& dotnet (Join-Path $out 'App.dll')
$code = $LASTEXITCODE
Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction SilentlyContinue
if ($code -ne 0) {
    Write-Host "FAIL: QueryCrossAssembly exited with $code"
    exit $code
}
exit 0
