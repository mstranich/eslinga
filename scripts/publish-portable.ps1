param(
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\eslinga-win-x64')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (Test-Path $OutputDir) {
    Remove-Item $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$projects = @(
    'src\Eslinga.Gancho\Eslinga.Gancho.csproj',
    'src\Eslinga.Cli\Eslinga.Cli.csproj',
    'src\Eslinga.Gui\Eslinga.Gui.csproj'
)

foreach ($proj in $projects) {
    $fullProj = Join-Path $repoRoot $proj
    Write-Host "Publishing $proj -> $OutputDir"
    & dotnet publish $fullProj -p:PublishProfile=win-x64-portable -o $OutputDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $proj with exit code $LASTEXITCODE"
    }
}

Write-Host "Portable bundle ready in: $OutputDir"
Get-ChildItem $OutputDir -Filter 'eslinga*.exe' | Select-Object Name, Length
