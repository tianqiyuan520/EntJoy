param(
    [switch] $PackArm64,
    [switch] $UseExistingPackages,
    [string] $PackageDir = (Join-Path $PSScriptRoot '..\..\artifacts\packages'),
    [ValidateSet('X64', 'Arm64')]
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$packageDir = [IO.Path]::GetFullPath($PackageDir)
$packageVersion = ([xml](Get-Content (Join-Path $repoRoot 'src\Directory.Build.props') -Raw)).Project.PropertyGroup.EntJoyVersion
if ($Architecture -ne [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture) {
    throw "Run with a $Architecture PowerShell process to validate the $Architecture consumer."
}
$rid = "win-$($Architecture.ToLowerInvariant())"
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$temp = Join-Path $tempRoot ('EntJoyConsumer_' + [Guid]::NewGuid().ToString('N'))
$previousCache = $env:NUGET_PACKAGES

function Invoke-Checked([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command exited with code $LASTEXITCODE" }
}

function Build-NativeCore([string] $Platform, [string] $Directory) {
    Invoke-Checked cmake @('-S', (Join-Path $repoRoot 'tools/NativeDllCore'), '-B', $Directory, '-A', $Platform)
    Invoke-Checked cmake @('--build', $Directory, '--config', 'Release')
}

try {
    if (-not $UseExistingPackages) {
        $x64 = Join-Path $temp 'x64'
        $arm64 = Join-Path $temp 'arm64'
        Build-NativeCore x64 $x64
        if ($PackArm64) { Build-NativeCore ARM64 $arm64 }
        foreach ($name in 'EntJoy.Mathematics', 'EntJoy.Collections', 'EntJoy.Jobs', 'EntJoy.ECS') {
            Invoke-Checked dotnet @('pack', (Join-Path $repoRoot "src/$name/$name.csproj"), '-c', 'Release', '-o', $packageDir,
                "-p:EntJoyNativeStageDir=$x64/Release/", "-p:EntJoyArm64NativeStageDir=$arm64/Release/", "-p:EntJoyPackArm64=$PackArm64")
        }
    }

    $env:NUGET_PACKAGES = Join-Path $temp 'packages'
    New-Item -ItemType Directory -Path $temp -Force | Out-Null
    $configPath = Join-Path $temp 'NuGet.Config'
    $config = [xml](Get-Content (Join-Path $PSScriptRoot 'NuGet.Config') -Raw)
    ($config.configuration.packageSources.add | Where-Object key -eq 'local-entjoy').value = $packageDir
    $config.Save($configPath)
    foreach ($name in 'NuGetConsumer', 'NuGetJobsConsumer') {
        $source = Join-Path $repoRoot "tests/$name"
        $consumer = Join-Path $temp $name
        New-Item -ItemType Directory -Path $consumer | Out-Null
        Copy-Item (Join-Path $source "$name.csproj"), (Join-Path $source '*.cs') $consumer
        $project = Join-Path $consumer "$name.csproj"
        $versionOption = "-p:EntJoyPackageVersion=$packageVersion"
        Invoke-Checked dotnet @('restore', $project, '-r', $rid, '--configfile', $configPath,
            '-p:SelfContained=false', $versionOption)

        $build = Join-Path $consumer 'build-output'
        Invoke-Checked dotnet @('build', $project, '-c', 'Release', '-r', $rid, '--self-contained', 'false', '--no-restore', '-o', $build, $versionOption)
        Invoke-Checked (Join-Path $build "$name.exe") @($Architecture)

        foreach ($library in 'NativeDll.dll', 'NativeTranspiled.dll') {
            Move-Item -LiteralPath (Join-Path $build $library) -Destination (Join-Path $build "$library.hidden")
        }
        Invoke-Checked (Join-Path $build "$name.exe") @($Architecture, '--fallback')

        $publish = Join-Path $temp "$name-publish"
        Invoke-Checked dotnet @('publish', $project, '-c', 'Release', '-r', $rid, '--self-contained', 'false', '--no-restore', '-o', $publish, $versionOption)
        Invoke-Checked (Join-Path $publish "$name.exe") @($Architecture)
    }
}
finally {
    $env:NUGET_PACKAGES = $previousCache
    if (Test-Path -LiteralPath $temp) {
        $resolvedTemp = (Resolve-Path -LiteralPath $temp).Path
        if (-not $resolvedTemp.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Consumer cleanup escaped the temporary directory.'
        }
        Remove-Item -LiteralPath $resolvedTemp -Recurse -Force
    }
}
