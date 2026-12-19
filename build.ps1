# Builds the native single-file exe into .\dist
# Requires the .NET 10 SDK and Visual Studio C++ build tools (for the NativeAOT linker).
param([string]$Version)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# The NativeAOT targets call vswhere.exe to locate the MSVC linker; it isn't on PATH by default.
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if (Test-Path $vsInstaller) { $env:PATH = "$vsInstaller;$env:PATH" }

# Generate the .exe icon once (drawn by the app itself) if it's missing.
if (-not (Test-Path app.ico)) {
    dotnet build -c Release -nologo -v q | Out-Null
    $tmp = Get-ChildItem -Recurse bin\Release -Filter ScreenshotPathClip.exe | Select-Object -First 1
    & $tmp.FullName --write-icon app.ico
    Start-Sleep -Milliseconds 300
}

$running = Get-Process ScreenshotPathClip -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $PSScriptRoot 'dist\ScreenshotPathClip.exe') }
if ($running) { Write-Host 'Stopping running copy so the exe can be replaced...'; $running | Stop-Process -Confirm:$false; Start-Sleep -Milliseconds 300 }

$versionArgs = @()
if ($Version) { $versionArgs += "-p:Version=$Version" }
dotnet publish -c Release -nologo -v q -o dist @versionArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Get-Item dist\ScreenshotPathClip.exe
Write-Host ("Built {0} ({1:N0} KB)" -f $exe.FullName, ($exe.Length / 1KB))
