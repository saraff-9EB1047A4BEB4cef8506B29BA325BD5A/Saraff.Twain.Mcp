param(
    [string]$Configuration = "Release",
    [string]$OutputRoot = "artifacts/hosts",
    [string]$Net48OutputRoot = "artifacts/hosts-net48"
)

$ErrorActionPreference = "Stop"
$project = "src/Saraff.Twain.Mcp.Host/Saraff.Twain.Mcp.Host.csproj"

foreach ($platform in @("x86", "x64")) {
    $net8Output = Join-Path $OutputRoot $platform
    $net48Output = Join-Path $Net48OutputRoot $platform

    if (Test-Path -LiteralPath $net8Output) {
        Remove-Item -LiteralPath $net8Output -Recurse -Force
    }

    if (Test-Path -LiteralPath $net48Output) {
        Remove-Item -LiteralPath $net48Output -Recurse -Force
    }

    dotnet build $project -c $Configuration -f "net8.0-windows" -p:PlatformTarget=$platform `
        -p:IntermediateOutputPath="obj/net8.0-windows/$platform/" -o $net8Output --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "net8 host build failed for $platform."
    }

    dotnet build $project -c $Configuration -f "net48" -p:PlatformTarget=$platform `
        -p:IntermediateOutputPath="obj/net48/$platform/" -o $net48Output --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "net48 host build failed for $platform."
    }
}

Write-Host "net8 hosts:"
Get-ChildItem -LiteralPath $OutputRoot -Recurse -Filter "Saraff.Twain.Mcp.Host.exe" |
    ForEach-Object { Write-Host "  $($_.FullName)" }

Write-Host "net48 hosts:"
Get-ChildItem -LiteralPath $Net48OutputRoot -Recurse -Filter "Saraff.Twain.Mcp.Host.exe" |
    ForEach-Object { Write-Host "  $($_.FullName)" }
