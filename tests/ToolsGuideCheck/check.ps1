# Tools guide coverage guard for this repository (CI, invoked by .github/workflows/jobsystem-ci.yml).
#
# What it protects: every tracked top-level tools/<directory>/ must be linked from tools/README.md.
# Local ignored build output is intentionally not part of the inventory.
# Exit code: 0 = all tracked tool directories are covered; 1 = at least one is missing from the guide.
# ASCII only on purpose: Windows PowerShell 5.1 reads non-BOM UTF-8 as ANSI and mangles it.
param(
    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Root)) {
    $Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}
$Root = (Resolve-Path -LiteralPath $Root).Path

Push-Location -LiteralPath $Root
try {
    $tracked = @(& git -c core.quotepath=false ls-files -- tools)
    if ($LASTEXITCODE -ne 0) { throw "git ls-files failed with exit code $LASTEXITCODE" }
    if ($tracked -notcontains 'tools/README.md') { throw 'tools/README.md must be tracked by git' }

    $directories = @($tracked | ForEach-Object {
            if ($_ -match '^tools/([^/]+)/') { $Matches[1] }
        } | Sort-Object -Unique)
    if ($directories.Count -eq 0) { throw 'no tracked tools directories found' }

    $guide = [IO.File]::ReadAllText((Join-Path $Root 'tools/README.md'), [Text.Encoding]::UTF8)
    $missing = @()
    foreach ($directory in $directories) {
        $link = '\]\((?:[^)\s]*/)?' + [regex]::Escape($directory) + '(?:/README\.md|/|#|\))'
        if ($guide -notmatch $link) { $missing += $directory }
    }
    if ($missing.Count -gt 0) {
        foreach ($directory in $missing) {
            Write-Host "FAIL tools/README.md does not link to tracked tools/$directory/"
        }
        exit 1
    }
    Write-Host "PASS tools guide: $($directories.Count) tracked directories are linked from tools/README.md"
    exit 0
}
finally {
    Pop-Location
}
