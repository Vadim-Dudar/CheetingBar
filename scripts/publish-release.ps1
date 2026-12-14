param(
    [string]$Version = "1.1.0",
    [string]$OutputDir = "",
    [switch]$CreateZip = $true,
    [string]$SignCertPath = "",
    [string]$SignCertPassword = "",
    [string]$SignCertThumbprint = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$RequireSigned = $false
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $sdkRoot = "C:\Program Files (x86)\Windows Kits\10\bin"
    if (Test-Path $sdkRoot) {
        $candidates = Get-ChildItem -Path $sdkRoot -Filter "signtool.exe" -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending
        if ($candidates -and $candidates.Count -gt 0) {
            return $candidates[0].FullName
        }
    }

    return $null
}

function Invoke-AuthenticodeSign {
    param(
        [string]$FilePath,
        [string]$CertPath,
        [string]$CertPassword,
        [string]$CertThumbprint,
        [string]$TimestampServer
    )

    $signTool = Find-SignTool
    if (-not $signTool) {
        throw "signtool.exe was not found in PATH or Windows 10/11 SDK."
    }

    $signArgs = @("sign", "/fd", "SHA256", "/tr", $TimestampServer, "/td", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($CertPath)) {
        if (-not (Test-Path $CertPath)) {
            throw "Signing certificate file not found: $CertPath"
        }

        $signArgs += @("/f", $CertPath)
        if (-not [string]::IsNullOrWhiteSpace($CertPassword)) {
            $signArgs += @("/p", $CertPassword)
        }
    }
    elseif (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
        $signArgs += @("/sha1", $CertThumbprint.Trim())
    }
    else {
        throw "No certificate path or thumbprint was provided for Authenticode signing."
    }

    $signArgs += $FilePath

    Write-Host "Signing $FilePath with Authenticode (SHA-256 + RFC 3161 timestamp)..." -ForegroundColor Cyan
    & $signTool @signArgs
    if ($LASTEXITCODE -ne 0) {
        throw "signtool sign failed with exit code $LASTEXITCODE"
    }

    Write-Host "Verifying Authenticode signature..." -ForegroundColor Cyan
    & $signTool verify /pa /v $FilePath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool verify failed with exit code $LASTEXITCODE"
    }
}

try {
    $hasCert = (-not [string]::IsNullOrWhiteSpace($SignCertPath)) -or (-not [string]::IsNullOrWhiteSpace($SignCertThumbprint))
    if ($RequireSigned -and -not $hasCert) {
        throw "Authenticode signing was required (-RequireSigned), but neither -SignCertPath nor -SignCertThumbprint was provided."
    }

    if ([string]::IsNullOrWhiteSpace($OutputDir)) {
        $OutputDir = "dist\CheetingBar-v$Version-win-x64"
    }

    $resolvedOut = if ([System.IO.Path]::IsPathRooted($OutputDir)) {
        $OutputDir
    } else {
        Join-Path $repoRoot $OutputDir
    }

    if (Test-Path $resolvedOut) {
        Remove-Item -Recurse -Force $resolvedOut
    }

    Write-Host "Restoring pinned NuGet dependencies in locked mode (packages.lock.json)..." -ForegroundColor Cyan

    dotnet restore "src\CheetingBar.App\CheetingBar.App.csproj" `
        -r win-x64 `
        -p:SelfContained=true `
        --locked-mode

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore --locked-mode failed with exit code $LASTEXITCODE"
    }

    Write-Host "Publishing self-contained single-file CheetingBar.App.exe v$Version (win-x64)..." -ForegroundColor Cyan

    dotnet publish "src\CheetingBar.App\CheetingBar.App.csproj" `
        -c Release `
        -r win-x64 `
        --self-contained true `
        --no-restore `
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
    if (-not (Test-Path $exePath)) {
        throw "Expected executable not found: $exePath"
    }

    if ($hasCert) {
        Invoke-AuthenticodeSign `
            -FilePath $exePath `
            -CertPath $SignCertPath `
            -CertPassword $SignCertPassword `
            -CertThumbprint $SignCertThumbprint `
            -TimestampServer $TimestampUrl
    }
    else {
        Write-Warning "No Authenticode certificate supplied; CheetingBar.App.exe is unsigned. Pass -SignCertPath or -SignCertThumbprint to sign releases."
    }

    $sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 1)
    Write-Host "Built standalone executable: $exePath ($sizeMb MB)" -ForegroundColor Green

    $checksumEntries = New-Object System.Collections.Generic.List[string]
    $exeHash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumEntries.Add("$exeHash  CheetingBar.App.exe")

    $zipPath = $null
    if ($CreateZip) {
        $zipPath = "$resolvedOut.zip"
        if (Test-Path $zipPath) {
            Remove-Item -Force $zipPath
        }

        Compress-Archive -Path "$resolvedOut\*" -DestinationPath $zipPath -CompressionLevel Optimal
        $zipSizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
        Write-Host "Created shareable archive: $zipPath ($zipSizeMb MB)" -ForegroundColor Green

        $zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $zipFileName = [System.IO.Path]::GetFileName($zipPath)
        $checksumEntries.Add("$zipHash  $zipFileName")
    }

    $distParent = Split-Path -Parent $resolvedOut
    $checksumsPath = Join-Path $distParent "SHA256SUMS.txt"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($checksumsPath, ($checksumEntries -join "`n") + "`n", $utf8NoBom)

    Write-Host "Generated SHA-256 checksums: $checksumsPath" -ForegroundColor Green
    foreach ($entry in $checksumEntries) {
        Write-Host "  $entry" -ForegroundColor Gray
    }
}
finally {
    Pop-Location
}
