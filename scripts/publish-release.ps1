param(
    [string]$Version = "1.0.0",
    [string]$OutputDir = "dist\CheetingBar-v1.0.0-win-x64",
    [switch]$CreateZip = $true
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    $resolvedOut = Join-Path $repoRoot $OutputDir
    if (Test-Path $resolvedOut) {
        Remove-Item -Recurse -Force $resolvedOut
    }

    Write-Host "Publishing self-contained single-file CheetingBar.App.exe v$Version (win-x64)..." -ForegroundColor Cyan

    dotnet publish "src\CheetingBar.App\CheetingBar.App.csproj" `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -p:Version=$Version `
        -o $resolvedOut

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    Copy-Item -Force (Join-Path $repoRoot "README.md") (Join-Path $resolvedOut "README.md")
    if (Test-Path (Join-Path $repoRoot "LICENSE")) {
        Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $resolvedOut "LICENSE")
    }

    $exePath = Join-Path $resolvedOut "CheetingBar.App.exe"
    $sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 1)
    Write-Host "Built standalone executable: $exePath ($sizeMb MB)" -ForegroundColor Green

    if ($CreateZip) {
        $zipPath = "$resolvedOut.zip"
        if (Test-Path $zipPath) {
            Remove-Item -Force $zipPath
        }

        Compress-Archive -Path "$resolvedOut\*" -DestinationPath $zipPath -CompressionLevel Optimal
        $zipSizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
        Write-Host "Created shareable archive: $zipPath ($zipSizeMb MB)" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
