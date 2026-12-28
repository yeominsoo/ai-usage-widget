param(
  [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist\AiUsageWidget"
$zip = Join-Path $root "dist\AiUsageWidget-win-x64.zip"
$tpl = Join-Path $root "dist-templates"

Get-Process -Name "AiUsageWidget" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

if (Test-Path $dist) {
  Get-ChildItem $dist -Force | Remove-Item -Recurse -Force
} else {
  New-Item -ItemType Directory -Path $dist -Force | Out-Null
}
if (Test-Path $zip) { Remove-Item $zip -Force }

$buildArgs = @(
  "build", (Join-Path $root "AiUsageWidget.csproj"),
  "-c", "Release",
  "-p:DebugType=none",
  "-p:DebugSymbols=false",
  "-o", $dist
)

if (-not [string]::IsNullOrWhiteSpace($Version)) {
  $cleanVer = $Version.Trim().TrimStart('v', 'V')
  $buildArgs += "-p:Version=$cleanVer"
  $buildArgs += "-p:AssemblyVersion=$cleanVer.0"
  $buildArgs += "-p:FileVersion=$cleanVer.0"
}

& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

# Keep distribution folder clean (single EXE + user guides; drop unused .exe.config if empty)
Get-ChildItem $dist -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $dist -Filter "*.exe.config" -ErrorAction SilentlyContinue | Remove-Item -Force

Copy-Item (Join-Path $tpl "*") $dist -Force
Compress-Archive -Path (Join-Path $dist "*") -DestinationPath $zip -Force

Write-Output ""
Write-Output "Distribution folder: $dist"
Write-Output "Distribution ZIP:    $zip"
Get-ChildItem $dist | Select-Object Name, Length
Get-Item $zip | Select-Object Name, Length
