param(
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\eslinga-win-x64'),
    [string]$Version = ''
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
    $publishArgs = @($fullProj, '-p:PublishProfile=win-x64-portable', '-o', $OutputDir)
    if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $publishArgs += "-p:Version=$Version"
    }
    & dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $proj with exit code $LASTEXITCODE"
    }
}

Get-ChildItem $OutputDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue | Remove-Item -Force
$licensePath = Join-Path $repoRoot 'LICENSE'
if (Test-Path $licensePath) {
    Copy-Item $licensePath -Destination (Join-Path $OutputDir 'LICENSE') -Force
}

Write-Host "Portable bundle ready in: $OutputDir"
Get-ChildItem $OutputDir -Filter 'eslinga*.exe' | Select-Object Name, Length
