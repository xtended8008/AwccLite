# Build AwLite.exe and awctl.exe using the built-in .NET Framework 4.x csc.exe (no SDK required).
param(
    [switch]$Install,
    [switch]$WarningsAsErrors
)

$ErrorActionPreference = 'Stop'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root 'src'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$common = @(
    '/nologo',
    '/optimize+',
    '/warn:4',
    '/r:System.Management.dll',
    '/r:System.Drawing.dll',
    '/r:System.ServiceProcess.dll'
)
if ($WarningsAsErrors) {
    $common += '/warnaserror+'
}

$traySources = @(
    'Awcc.cs', 'AwccServices.cs', 'DellSmbios.cs', 'SmbiosTokens.cs',
    'Display.cs', 'Power.cs', 'Modes.cs', 'Config.cs', 'Tray.cs'
)
$cliSources = @(
    'Awcc.cs', 'AwccServices.cs', 'DellSmbios.cs', 'SmbiosTokens.cs',
    'Power.cs', 'Modes.cs', 'Config.cs', 'Cli.cs'
)

Push-Location $src
try {
    & $csc @common '/target:winexe' "/out:$dist\AwLite.exe" '/win32manifest:AwLite.manifest' '/r:System.Windows.Forms.dll' @traySources
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    & $csc @common '/target:exe' "/out:$dist\awctl.exe" '/win32manifest:awctl.manifest' @cliSources
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}

Write-Host "Built $dist\AwLite.exe and $dist\awctl.exe"

if ($Install) {
    $installDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AwLite'
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Copy-Item (Join-Path $dist 'AwLite.exe'), (Join-Path $dist 'awctl.exe') -Destination $installDir -Force
    Write-Host "Installed to $installDir"
}
