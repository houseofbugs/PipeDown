param([switch]$BundleDriver)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
[xml]$csprojXml = Get-Content (Join-Path $root 'PipeDown.csproj')
$appVersion = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if (-not $appVersion) { throw "Could not determine <Version> from PipeDown.csproj" }
$instProgText = Get-Content (Join-Path $PSScriptRoot 'InstallerProgram.cs') -Raw
if ($instProgText -notmatch "AppVersion\s*=\s*""$([regex]::Escape($appVersion))""") {
    throw "Version mismatch: PipeDown.csproj is $appVersion, update InstallerProgram.cs AppVersion to match!"
}
Write-Host "Building PipeDown v$appVersion deliverables..."
$instDir = $PSScriptRoot
$distDir = Join-Path $root 'dist'
$portableDir = Join-Path $distDir 'PipeDown-Portable-win-x64'
$portableZip = Join-Path $distDir 'PipeDown-Portable-win-x64.zip'
$setupOut = Join-Path $distDir 'PipeDown_Setup.exe'
$ico = Join-Path $root 'PipeDown.ico'

# Stage in %TEMP% to avoid cloud-sync / antivirus file-watcher locks during compression
$tempBuildRoot = Join-Path $env:TEMP ("PipeDown_Build_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$tempPortable = Join-Path $tempBuildRoot 'portable'
$tempStage = Join-Path $tempBuildRoot 'setup_stage'
$tempPortableZip = Join-Path $tempBuildRoot 'PipeDown-Portable-win-x64.zip'
$tempPayloadZip = Join-Path $tempBuildRoot 'payload.zip'
$tempSetupExe = Join-Path $tempBuildRoot 'PipeDown_Setup.exe'

try {
    New-Item -ItemType Directory -Force -Path $tempPortable | Out-Null
    New-Item -ItemType Directory -Force -Path $tempStage | Out-Null

    Write-Host "1. Publishing Self-Contained PipeDown (Release win-x64)..."
    dotnet publish "$root\PipeDown.csproj" -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $tempPortable
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with code $LASTEXITCODE" }

    Remove-Item "$tempPortable\*.pdb", "$tempPortable\*.lib", "$tempPortable\DirectML.Debug.dll", "$tempPortable\selfcheck_report.txt" -Force -ErrorAction SilentlyContinue

    if ($BundleDriver) {
        Write-Host "1b. Bundling Authenticode-verified VB-Audio Virtual Cable pack (offline)..."
        $tempDriversDir = Join-Path $tempPortable 'Drivers'
        New-Item -ItemType Directory -Force -Path $tempDriversDir | Out-Null
        $localDriverZip = Join-Path $root 'Drivers\VBCABLE_Driver_Pack.zip'
        $bundleZipPath = Join-Path $tempDriversDir 'VBCABLE_Driver_Pack.zip'

        if (Test-Path $localDriverZip) {
            Copy-Item $localDriverZip -Destination $bundleZipPath -Force
        } else {
            $vbDownloadUrls = @(
                'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip',
                'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack47.zip',
                'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip'
            )
            $fetched = $false
            foreach ($url in $vbDownloadUrls) {
                try {
                    Invoke-WebRequest -Uri $url -OutFile $bundleZipPath -UseBasicParsing -TimeoutSec 25
                    if ((Test-Path $bundleZipPath) -and ((Get-Item $bundleZipPath).Length -gt 100000)) {
                        $fetched = $true
                        break
                    }
                } catch {
                    Remove-Item $bundleZipPath -Force -ErrorAction SilentlyContinue
                }
            }
            if (-not $fetched) { throw "Failed to download official VBCABLE_Driver_Pack.zip from download.vb-audio.com" }
        }

        $vbVerifyDir = Join-Path $tempBuildRoot 'vb_verify'
        New-Item -ItemType Directory -Force -Path $vbVerifyDir | Out-Null
        [System.IO.Compression.ZipFile]::ExtractToDirectory($bundleZipPath, $vbVerifyDir)
        $setup64 = Join-Path $vbVerifyDir 'VBCABLE_Setup_x64.exe'
        if (-not (Test-Path $setup64)) { throw "VBCABLE_Setup_x64.exe missing in bundled driver pack!" }
        $pVerify = Start-Process -FilePath (Join-Path $tempPortable 'PipeDown.exe') -ArgumentList @('--verify-vbcable', "`"$setup64`"") -Wait -PassThru
        if ($pVerify.ExitCode -ne 0) { throw "Bundled VB-Cable Authenticode verification failed with exit code $($pVerify.ExitCode)!" }
        Write-Host "    Bundled & Verified: Drivers\VBCABLE_Driver_Pack.zip ($('{0:N2}' -f ((Get-Item $bundleZipPath).Length / 1MB)) MB)"
    } else {
        Write-Host "1b. Public release mode: skipping bundled VB-Audio driver (app fetches signed official pack on user click from download.vb-audio.com)."
    }

    Write-Host "2. Creating Portable Release ZIP..."
    [System.IO.Compression.ZipFile]::CreateFromDirectory($tempPortable, $tempPortableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    Write-Host "3. Staging offline self-contained payload for PipeDown_Setup.exe..."
    Copy-Item "$tempPortable\*" -Destination $tempStage -Recurse -Force

    $csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    Write-Host "4. Compiling Uninstall.exe..."
    & $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$ico" "/out:$tempStage\Uninstall.exe" "$instDir\UninstallProgram.cs"
    if ($LASTEXITCODE -ne 0) { throw "Uninstall.exe compile failed" }

    [System.IO.Compression.ZipFile]::CreateFromDirectory($tempStage, $tempPayloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    Write-Host "5. Compiling single-file offline PipeDown_Setup.exe..."
    & $csc /nologo /target:winexe /platform:x64 /optimize+ `
        "/win32icon:$ico" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
        /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
        "/resource:$tempPayloadZip,PipeDownSetup.payload.zip" `
        "/resource:$ico,PipeDownSetup.PipeDown.ico" `
        "/out:$tempSetupExe" `
        "$instDir\InstallerProgram.cs"
    if ($LASTEXITCODE -ne 0) { throw "PipeDown_Setup.exe compile failed" }

    Write-Host "6. Copying verified deliverables to $distDir..."
    Remove-Item $distDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $portableDir | Out-Null

    Copy-Item "$tempPortable\*" -Destination $portableDir -Recurse -Force
    Copy-Item $tempPortableZip -Destination $portableZip -Force
    Copy-Item $tempSetupExe -Destination $setupOut -Force

    $shaSetup = (Get-FileHash -Path $setupOut -Algorithm SHA256).Hash.ToLowerInvariant()
    $shaZip = (Get-FileHash -Path $portableZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $shaContent = "$shaSetup  PipeDown_Setup.exe`n$shaZip  PipeDown-Portable-win-x64.zip`n"
    [System.IO.File]::WriteAllText((Join-Path $distDir 'SHA256SUMS.txt'), $shaContent, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "Done! Deliverables created in: $distDir"
}
finally {
    Remove-Item $tempBuildRoot -Recurse -Force -ErrorAction SilentlyContinue
}
