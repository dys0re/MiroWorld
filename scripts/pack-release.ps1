[CmdletBinding()]
param(
    [string]$Version = "0.9.2",
    [string]$OutputDir = "artifacts\releases",
    [string]$NuGetSource = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-DotNet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
Push-Location -LiteralPath $repoRoot
try {
    $stage = Join-Path $repoRoot 'artifacts\stage'
    $stageApp = Join-Path $stage 'app'
    $artifacts = Join-Path $repoRoot 'artifacts'
    foreach ($path in @($artifacts, $stage)) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to stage through a reparse point: $path"
        }
    }
    if (Test-Path -LiteralPath $stage) {
        $resolvedStage = (Resolve-Path -LiteralPath $stage).ProviderPath
        if ($resolvedStage -ne $stage) {
            throw "Refusing to clean unexpected staging path: $resolvedStage"
        }
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
    $null = New-Item -ItemType Directory -Path $stageApp -Force

    $publishOptions = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version")
    if ($NuGetSource) {
        $publishOptions += "-p:RestoreSources=$NuGetSource"
    }
    foreach ($project in @('MiroWorld.Host', 'MiroWorld.SessionAgent', 'MiroWorld.Mcp')) {
        $publishDir = Join-Path $stage $project
        Invoke-DotNet (@('publish', "src\$project\$project.csproj", '-o', $publishDir) + $publishOptions)
        Get-ChildItem -LiteralPath $publishDir -Force | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $stageApp -Recurse -Force
        }
    }

    $required = @(
        'MiroWorld.Host.exe', 'MiroWorld.Host.dll', 'MiroWorld.Host.deps.json', 'MiroWorld.Host.runtimeconfig.json',
        'MiroWorld.SessionAgent.exe', 'MiroWorld.SessionAgent.dll', 'MiroWorld.SessionAgent.deps.json', 'MiroWorld.SessionAgent.runtimeconfig.json',
        'MiroWorld.Mcp.exe', 'MiroWorld.Mcp.dll', 'MiroWorld.Mcp.deps.json', 'MiroWorld.Mcp.runtimeconfig.json',
        'MiroWorld.Core.dll', 'MiroWorld.Windows.dll',
        'assets\miroworld.ico', 'assets\miroworld-icon.png'
    )
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $stageApp $name) -PathType Leaf)) {
            throw "Missing required staged file: $name"
        }
    }

    $null = New-Item -ItemType Directory -Path $OutputDir -Force
    Invoke-DotNet @('tool', 'run', 'vpk', 'pack', '--packId', 'MiroWorld', '--packVersion', $Version, '--runtime', 'win-x64',
        '--packDir', 'artifacts\stage\app', '--mainExe', 'MiroWorld.Host.exe', '--packTitle', 'MiroWorld',
        '--packAuthors', 'MiroWorld', '--icon', 'assets\miroworld.ico', '--outputDir', $OutputDir)

    $sums = @(Get-ChildItem -LiteralPath $OutputDir -File | Where-Object {
        $_.Extension -in '.exe', '.nupkg', '.json'
    } | Sort-Object Name | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
    })
    [IO.File]::WriteAllLines((Join-Path (Resolve-Path -LiteralPath $OutputDir).ProviderPath 'SHA256SUMS.txt'),
        [string[]]$sums, [Text.UTF8Encoding]::new($false))
}
finally {
    Pop-Location
}
