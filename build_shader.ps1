param(
    [string]$UnityExe = "C:\Program Files\Unity\Hub\Editor\2021.3.28f1\Editor\Unity.exe"
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$UnityProjectDir = Join-Path $ProjectRoot "unity_shader_builder"
$LogDir = Join-Path $UnityProjectDir "Logs"
$LogFile = Join-Path $LogDir "build_shader.log"
$BundlePath = Join-Path $ProjectRoot "assets\bundles\tsdynamicfov_shaders.bundle"

if (!(Test-Path $UnityExe)) {
    throw "Unity Editor not found at: $UnityExe"
}

New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
New-Item -ItemType Directory -Path (Split-Path -Parent $BundlePath) -Force | Out-Null

if (Test-Path $LogFile) {
    Remove-Item $LogFile -Force
}

Write-Host "=== Building TSDynamicFoV Shader AssetBundle ===" -ForegroundColor Cyan
$proc = Start-Process -FilePath $UnityExe -ArgumentList @(
    "-batchmode",
    "-force-d3d11",
    "-quit",
    "-projectPath", "`"$UnityProjectDir`"",
    "-executeMethod", "BuildFoVBundle.Build",
    "-logFile", "`"$LogFile`""
) -PassThru -WindowStyle Hidden

if (-not $proc.WaitForExit(180000)) {
    try { $proc.Kill() } catch { }
    throw "Unity batchmode shader build timed out after 180 seconds. Check $LogFile"
}

if ($proc.ExitCode -ne 0) {
    if (Test-Path $LogFile) {
        Write-Host "=== Unity Log Tail ===" -ForegroundColor Red
        Get-Content $LogFile -Tail 60
    }
    throw "Unity batchmode shader build failed with exit code $($proc.ExitCode)"
}

if (!(Test-Path $BundlePath)) {
    throw "Expected AssetBundle not produced at $BundlePath"
}

$bundleItem = Get-Item $BundlePath
if ($bundleItem.Length -le 1024) {
    throw "AssetBundle at $BundlePath is unexpectedly small ($($bundleItem.Length) bytes)."
}

$headerBytes = [System.IO.File]::ReadAllBytes($BundlePath) | Select-Object -First 7
$header = [System.Text.Encoding]::ASCII.GetString($headerBytes)
if ($header -ne "UnityFS") {
    throw "AssetBundle header mismatch: expected 'UnityFS', got '$header'."
}

if (Test-Path $LogFile) {
    $shaderIssues = Select-String -Path $LogFile -Pattern "Shader error|Shader warning|TSDynamicFoV|error CS" -CaseSensitive:$false
    foreach ($hit in $shaderIssues) {
        Write-Host $hit.Line
    }
    $fatalErrors = Select-String -Path $LogFile -Pattern "Shader error|error CS" -CaseSensitive:$false
    if ($fatalErrors) {
        throw "Shader/script compilation errors detected in $LogFile"
    }
}

Write-Host "Verified shader AssetBundle: $BundlePath ($($bundleItem.Length) bytes, header=$header)" -ForegroundColor Green
