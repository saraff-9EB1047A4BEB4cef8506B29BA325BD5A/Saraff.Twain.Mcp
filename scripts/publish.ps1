param(
    [string]$Configuration = "Release",
    [string]$OutputRoot = "artifacts/publish"
)

$ErrorActionPreference = "Stop"

powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "build-hosts.ps1") -Configuration $Configuration

$win = Join-Path $OutputRoot "win-x64"
dotnet publish "src/Saraff.Twain.Mcp/Saraff.Twain.Mcp.csproj" -c $Configuration -f "net8.0-windows" -r "win-x64" --self-contained false -o $win --nologo
if ($LASTEXITCODE -ne 0) { throw "Windows publish failed." }

$hosts = Join-Path (Join-Path "artifacts" "hosts") "*"
$hostsDestination = Join-Path $win "hosts"
New-Item -ItemType Directory -Path $hostsDestination -Force | Out-Null
Copy-Item -Path $hosts -Destination $hostsDestination -Recurse -Force

$net48Hosts = Join-Path (Join-Path "artifacts" "hosts-net48") "*"
$net48Destination = Join-Path $win "hosts-net48"
New-Item -ItemType Directory -Path $net48Destination -Force | Out-Null
Copy-Item -Path $net48Hosts -Destination $net48Destination -Recurse -Force

$linux = Join-Path $OutputRoot "linux-x64"
dotnet publish "src/Saraff.Twain.Mcp/Saraff.Twain.Mcp.csproj" -c $Configuration -f "net8.0" -r "linux-x64" --self-contained false -o $linux --nologo
if ($LASTEXITCODE -ne 0) { throw "Linux publish failed." }

Write-Host "Published:"
Write-Host "  Windows: $win"
Write-Host "  Linux:   $linux"
