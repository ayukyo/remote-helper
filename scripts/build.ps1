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
        $required = @(
            'RemoteHelper.exe',
            'seed.json',
            'ui\index.html',
            'ui\app.js',
            'ui\remote-core.js'
        )
        foreach ($rel in $required) {
            $file = Join-Path $outDir $rel
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
                throw "Published package is missing $rel"
            }
        }
        $zip = Join-Path $root "dist\RemoteHelper-$Runtime.zip"
        if (Test-Path -LiteralPath $zip) {
            Remove-Item -LiteralPath $zip -Force
        }
        # The freshly published executable may be scanned by antivirus for a moment.
        $archived = $false
        for ($attempt = 1; $attempt -le 4 -and -not $archived; $attempt++) {
            try {
                Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zip -CompressionLevel Optimal -ErrorAction Stop
                $archived = $true
            }
            catch {
                if ($attempt -eq 4) { throw }
                Start-Sleep -Seconds (2 * $attempt)
            }
        }
        Write-Host "Published: $outDir"
        Write-Host "Archive:   $zip"
    }
}
finally {
    Pop-Location
}
