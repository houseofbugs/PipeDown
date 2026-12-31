<#
.SYNOPSIS
    Builds PipeDown for Linux x64 locally inside WSL2 Ubuntu-22.04 (glibc 2.35),
    runs the 17-part automated --check suite, packages .deb + portable .tar.gz
    into Linux/dist/, and optionally runs a full apt install/uninstall smoke test.
#>
param(
    [switch]$SmokeTest,
    [switch]$ForceRebuildNative,
    [string]$Distro = "Ubuntu-22.04",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$drive = $repoRoot.Substring(0, 1).ToLowerInvariant()
$rest = $repoRoot.Substring(2).Replace("\", "/")
$wslRepoPath = "/mnt/$drive$rest"

$envPrefix = ""
if ($ForceRebuildNative) { $envPrefix += "FORCE_REBUILD=1 " }
if (-not [string]::IsNullOrWhiteSpace($Version)) { $envPrefix += "PIPEDOWN_VERSION=$Version " }

$smokeCmd = ""
if ($SmokeTest) {
    $smokeCmd = @'
DEB_FILE="$(ls Linux/dist/pipedown_*_amd64.deb | head -n 1)"
echo "=== Local WSL2 apt install & --check smoke test ==="
cp "$DEB_FILE" /tmp/pipedown_smoke.deb
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq /tmp/pipedown_smoke.deb
/usr/bin/pipedown --version
/usr/bin/pipedown --check
DEBIAN_FRONTEND=noninteractive apt-get remove -y -qq pipedown
rm -f /tmp/pipedown_smoke.deb
echo "=== LOCAL WSL2 .DEB SMOKE TEST PASSED ==="
'@
}

$bashBody = @"
set -euo pipefail
source /etc/profile.d/pipedown-dev.sh 2>/dev/null || true
cd "$wslRepoPath"
${envPrefix}bash Linux/Packaging/build_native_libs.sh
${envPrefix}bash Linux/Packaging/build_deb.sh
$smokeCmd
"@

$tmpSh = Join-Path $env:TEMP "pipedown_wsl_build.sh"
[System.IO.File]::WriteAllText($tmpSh, ($bashBody -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
$tmpDrive = $tmpSh.Substring(0, 1).ToLowerInvariant()
$tmpRest = $tmpSh.Substring(2).Replace("\", "/")
$wslTmpSh = "/mnt/$tmpDrive$tmpRest"

$sw = [System.Diagnostics.Stopwatch]::StartNew()
wsl -d $Distro -u root -- bash $wslTmpSh
$rc = $LASTEXITCODE
$sw.Stop()
Remove-Item $tmpSh -Force -ErrorAction SilentlyContinue

if ($rc -ne 0) {
    throw "Local WSL2 Linux build failed with exit code $rc!"
}
Write-Host "Local WSL2 Linux build completed in $([math]::Round($sw.Elapsed.TotalSeconds, 1))s."
