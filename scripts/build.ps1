[CmdletBinding()]
param(
    [ValidateSet('Build', 'Test', 'Publish', 'All')]
    [string]$Task = 'All',
    [ValidateSet('win-x64')]
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\RemoteHelper\RemoteHelper.csproj'
$tests = Join-Path $root 'tests\native\RemoteHelper.Tests.csproj'

function Invoke-Dotnet {
    param([string[]]$DotnetArgs)
    Write-Host "> dotnet $($DotnetArgs -join ' ')"
    & dotnet @DotnetArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet exited with code $LASTEXITCODE"
    }
}

Push-Location $root
try {
    if ($Task -eq 'Build') {
        Invoke-Dotnet @('build', $project, '-c', 'Release')
    }
    if ($Task -eq 'Test' -or $Task -eq 'All') {
        Invoke-Dotnet @('run', '--project', $tests, '-c', 'Release')
    }
    if ($Task -eq 'Publish' -or $Task -eq 'All') {
        $outDir = Join-Path $root "dist\$Runtime"
        if (Test-Path -LiteralPath $outDir) {
            Remove-Item -LiteralPath $outDir -Recurse -Force
        }
        Invoke-Dotnet @(
            'publish', $project,
            '-c', 'Release',
            '-r', $Runtime,
            '--self-contained', 'true',
            '-o', $outDir,
            '-p:DebugType=None',
            '-p:DebugSymbols=false'
        )
        $exe = Join-Path $outDir 'RemoteHelper.exe'
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
            throw 'Published output is missing RemoteHelper.exe'
        }
        # UI and seed are embedded in the main assembly; ship one standalone EXE.
        $releaseDir = Join-Path $root 'dist'
        $singleExe = Join-Path $releaseDir 'RemoteHelper.exe'
        if (Test-Path -LiteralPath $singleExe) {
            Remove-Item -LiteralPath $singleExe -Force
        }
        Copy-Item -LiteralPath $exe -Destination $singleExe
        $size = (Get-Item -LiteralPath $singleExe).Length
        Write-Host "Published: $singleExe ($size bytes)"
    }
}
finally {
    Pop-Location
}
