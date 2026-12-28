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

$publishArgs = @(
  "publish", (Join-Path $root "AiUsageWidget.csproj"),
  "-c", "Release",
  "-r", "win-x64",
  "--self-contained", "true",
  "-p:PublishSingleFile=true",
  "-p:IncludeNativeLibrariesForSelfExtract=true",
  "-p:DebugType=none",
  "-p:DebugSymbols=false",
  "-o", $dist
)

if (-not [string]::IsNullOrWhiteSpace($Version)) {
  $cleanVer = $Version.Trim().TrimStart('v', 'V')
  $publishArgs += "-p:Version=$cleanVer"
  $publishArgs += "-p:AssemblyVersion=$cleanVer.0"
  $publishArgs += "-p:FileVersion=$cleanVer.0"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Copy-Item (Join-Path $tpl "*") $dist -Force
Compress-Archive -Path (Join-Path $dist "*") -DestinationPath $zip -Force

Write-Output ""
Write-Output "Distribution folder: $dist"
Write-Output "Distribution ZIP:    $zip"
Get-ChildItem $dist | Select-Object Name, Length
Get-Item $zip | Select-Object Name, Length
