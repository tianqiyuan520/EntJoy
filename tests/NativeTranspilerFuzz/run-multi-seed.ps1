# Multi-seed AutoSIMD differential fuzz runner.
# Pure ASCII for Windows PowerShell 5.1. Requires CMake + MSVC/ClangCL.
param(
    [string]$Salts = '0,1,2',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [int]$Parallelism = 2
)

$ErrorActionPreference = 'Continue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$projectDir = $PSScriptRoot
$generator = Join-Path $projectDir 'generate.py'
$project = Join-Path $projectDir 'NativeTranspilerFuzz.csproj'
$exe = Join-Path $projectDir ("bin\{0}\net8.0\NativeTranspilerFuzz.exe" -f $Configuration)
$failures = @()
$saltList = @($Salts -split ',' | ForEach-Object { [int]$_.Trim() })

Push-Location $root
try {
    foreach ($salt in $saltList) {
        Write-Host ("=== fuzz salt={0} configuration={1}" -f $salt, $Configuration)
        & python $generator --salt $salt
        if ($LASTEXITCODE -ne 0) { $failures += ("salt {0} generate exit={1}" -f $salt, $LASTEXITCODE); continue }

        & dotnet build $project -c $Configuration -p:EntJoyNativeParallelism=$Parallelism --nologo
        if ($LASTEXITCODE -ne 0) { $failures += ("salt {0} build exit={1}" -f $salt, $LASTEXITCODE); continue }

        & $exe
        if ($LASTEXITCODE -ne 0) { $failures += ("salt {0} run exit={1}" -f $salt, $LASTEXITCODE) }
    }
}
finally {
    # Always restore the checked-in default-salt generation.
    & python $generator --salt 0 | Out-Null
    & python $generator --check
    if ($LASTEXITCODE -ne 0) { $failures += 'default-salt regeneration check failed' }
    Pop-Location
}

if ($failures.Count -gt 0) {
    Write-Host ("FAIL multi-seed fuzz: " + ($failures -join '; '))
    exit 1
}
Write-Host ("PASS multi-seed fuzz: salts=" + ($saltList -join ','))
exit 0
