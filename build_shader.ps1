param(
    [string]$UnityExe = "C:\Program Files\Unity\Hub\Editor\2021.3.28f1\Editor\Unity.exe",
    [switch]$CheckOnly
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$UnityProjectDir = Join-Path $ProjectRoot "unity_shader_builder"
$LogDir = Join-Path $UnityProjectDir "Logs"
$LogFile = Join-Path $LogDir "build_shader.log"
$BundlePath = Join-Path $ProjectRoot "assets\bundles\tsdynamicfov_shaders.bundle"

$StampPath = "$BundlePath.sha256"

# Checkout times vary across machines. Record normalized shader inputs and the exact bundle.
function Get-FoVShaderStamp {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $lines = foreach ($inputPath in @(
            "Assets/Shaders/TSDynamicFoV.shader",
            "Assets/Shaders/FoVPcss.cginc",
            "Assets/Editor/BuildFoVBundle.cs",
            "ProjectSettings/ProjectVersion.txt"
        )) {
            $text = [IO.File]::ReadAllText((Join-Path $UnityProjectDir $inputPath)).Replace("`r`n", "`n")
            $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))).Replace("-", "")
            "$hash  $inputPath"
        }
        $bundleHash = (Get-FileHash -LiteralPath $BundlePath -Algorithm SHA256).Hash
        ($lines + "$bundleHash  tsdynamicfov_shaders.bundle") -join "`n"
    }
    finally { $sha.Dispose() }
}

if ($CheckOnly) {
    if (!(Test-Path -LiteralPath $BundlePath) -or !(Test-Path -LiteralPath $StampPath)) { return $false }
    return [IO.File]::ReadAllText($StampPath).Replace("`r`n", "`n").TrimEnd() -ceq (Get-FoVShaderStamp)
}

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

[IO.File]::WriteAllText($StampPath, (Get-FoVShaderStamp) + "`n", [Text.Encoding]::ASCII)
Write-Host "Verified shader AssetBundle: $BundlePath ($($bundleItem.Length) bytes, header=$header)" -ForegroundColor Green
