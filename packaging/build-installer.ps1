param(
    [Parameter(Mandatory = $true)]
    [string]$NsisCompilerPath
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repositoryRoot 'src/Nds.Desktop/Nds.Desktop.csproj'
$publishPath = Join-Path $repositoryRoot 'artifacts/desktop'
$scriptPath = Join-Path $PSScriptRoot 'installer.nsi'
$expectedOutput = Join-Path $repositoryRoot 'artifacts/NetworkDiagnosticsStudio-win-x64-Setup.exe'

if (-not (Test-Path -LiteralPath $NsisCompilerPath -PathType Leaf)) {
    throw "NSIS compiler was not found: $NsisCompilerPath"
}
if (-not (Test-Path -LiteralPath $publishPath -PathType Container)) {
    throw "Self-contained desktop publish folder was not found: $publishPath"
}
if (-not (Test-Path -LiteralPath (Join-Path $publishPath 'NetworkDiagnosticsStudio.exe') -PathType Leaf)) {
    throw 'The publish folder does not contain NetworkDiagnosticsStudio.exe.'
}

[xml]$project = [System.IO.File]::ReadAllText($projectPath)
$versionNode = $project.SelectSingleNode('//Version')
if ($null -eq $versionNode -or $versionNode.InnerText -notmatch '^\d+\.\d+\.\d+$') {
    throw 'The desktop project must define a numeric three-part release version.'
}

Push-Location $repositoryRoot
try {
    # NSIS normally changes its working directory to the script directory. Keep the repository root so the script's artifact paths resolve consistently.
    & $NsisCompilerPath '/NOCD' '/V2' "/DPRODUCT_VERSION=$($versionNode.InnerText)" $scriptPath
    if ($LASTEXITCODE -ne 0) {
        throw "NSIS compiler failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

if (-not (Test-Path -LiteralPath $expectedOutput -PathType Leaf)) {
    throw "NSIS did not create the expected installer: $expectedOutput"
}

Write-Output "Created $expectedOutput"
