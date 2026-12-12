param(
    [string]$Configuration = "Release",
    [string]$GameSlug = "talespire",
    [string]$ProfileName = "ModDevMain",
    [string]$GaleProfileDir = (Join-Path $env:APPDATA "com.kesomannen.gale\$GameSlug\profiles\$ProfileName"),
    [string]$GaleExe = "C:\Program Files\Gale\gale.exe",
    [switch]$RebuildShader,
    [switch]$SkipGale,
    [switch]$Launch
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csproj = Join-Path $ProjectRoot "TSDynamicFoV.csproj"
$PluginCsPath = Join-Path $ProjectRoot "src\Plugin.cs"
$ShaderBundlePath = Join-Path $ProjectRoot "assets\bundles\tsdynamicfov_shaders.bundle"
$BuildShaderScript = Join-Path $ProjectRoot "build_shader.ps1"
$ManifestPath = Join-Path $ProjectRoot "thunderstore\manifest.json"
$TomlPath = Join-Path $ProjectRoot "thunderstore.toml"
$ReadmePath = Join-Path $ProjectRoot "README.md"
$ChangelogPath = Join-Path $ProjectRoot "CHANGELOG.md"
$IconPath = Join-Path $ProjectRoot "thunderstore\icon.png"
$LicensePath = Join-Path $ProjectRoot "LICENSE"
$NoticesPath = Join-Path $ProjectRoot "THIRD-PARTY-NOTICES.md"

# Single-source version validation across csproj, Plugin.cs, manifest.json, and thunderstore.toml
$Manifest = Get-Content $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$Version = $Manifest.version_number
$ModName = $Manifest.name
$DllFileName = "$ModName.dll"

if ($ModName -cne "TSDynamicFoV" -or $Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Unexpected mod name or version in manifest.json."
}
$PackageReadme = Join-Path $ProjectRoot "thunderstore\README.md"
if ([IO.File]::ReadAllText($ReadmePath) -cne [IO.File]::ReadAllText($PackageReadme)) {
    throw "README.md and thunderstore/README.md must match."
}

if ($Manifest.description.Length -gt 250) {
    throw "manifest.json description exceeds Thunderstore 250-char limit ($($Manifest.description.Length) chars)."
}

[xml]$CsprojXml = Get-Content $Csproj -Raw -Encoding UTF8
$CsprojVersion = $CsprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($CsprojVersion -ne $Version) {
    throw "Version mismatch: TSDynamicFoV.csproj has '$CsprojVersion' but manifest.json has '$Version'."
}

$PluginText = Get-Content $PluginCsPath -Raw -Encoding UTF8
if ($PluginText -match 'PluginVersion\s*=\s*"([^"]+)"') {
    $PluginVersion = $Matches[1]
    if ($PluginVersion -ne $Version) {
        throw "Version mismatch: src/Plugin.cs has '$PluginVersion' but manifest.json has '$Version'."
    }
} else {
    throw "Could not parse PluginVersion in src/Plugin.cs."
}

$TomlText = Get-Content -LiteralPath $TomlPath -Raw -Encoding UTF8
if ($TomlText -notmatch '(?m)^versionNumber\s*=\s*"([^"]+)"' -or $Matches[1] -ne $Version) {
    throw "Version mismatch between thunderstore.toml and manifest.json."
}
if ($TomlText -notmatch '(?m)^description\s*=\s*"([^"]+)"' -or $Matches[1] -cne $Manifest.description) {
    throw "Description mismatch between thunderstore.toml and manifest.json."
}

if ($RebuildShader -or -not (& $BuildShaderScript -CheckOnly)) {
    Write-Host "=== Building Shader AssetBundle ===" -ForegroundColor Cyan
    & $BuildShaderScript
    if (-not (& $BuildShaderScript -CheckOnly)) {
        throw "Shader AssetBundle build failed."
    }
}

Write-Host "=== Building $ModName v$Version ($Configuration) ===" -ForegroundColor Cyan
dotnet build $Csproj -c $Configuration --nologo "-p:GaleProfileDir=$GaleProfileDir"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$DllPath = Join-Path $ProjectRoot "bin\$Configuration\netstandard2.1\$DllFileName"
if (!(Test-Path $DllPath)) {
    throw "Built DLL not found at $DllPath"
}
$Checks = Join-Path $ProjectRoot "tests\VerifyDynamicFoV"
dotnet run --project $Checks -c $Configuration -- $DllPath $ShaderBundlePath
if ($LASTEXITCODE -ne 0) {
    throw "Verification failed. Package was not created."
}
$BuiltDllLength = (Get-Item $DllPath).Length
$BuiltDllHash = (Get-FileHash -LiteralPath $DllPath -Algorithm SHA256).Hash

$DistDir = Join-Path $ProjectRoot "dist"
if (!(Test-Path $DistDir)) {
    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
}
$ZipPath = Join-Path $DistDir "$ModName-$Version.zip"

if (Test-Path $ZipPath) {
    Remove-Item $ZipPath -Force
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $ManifestPath, "manifest.json") | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $ReadmePath, "README.md") | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $IconPath, "icon.png") | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $ChangelogPath, "CHANGELOG.md") | Out-Null
    if (Test-Path $LicensePath) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $LicensePath, "LICENSE") | Out-Null
    }
    if (Test-Path $NoticesPath) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $NoticesPath, "THIRD-PARTY-NOTICES.md") | Out-Null
    }
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $DllPath, "plugins/$DllFileName") | Out-Null
}
finally {
    $archive.Dispose()
}

Write-Host "Created release package zip: $ZipPath ($BuiltDllLength bytes DLL, SHA256=$BuiltDllHash)" -ForegroundColor Green

if ($SkipGale) {
    Write-Host "Skipping Gale import (-SkipGale specified)." -ForegroundColor Yellow
    return
}

$tsProc = Get-Process -Name "TaleSpire" -ErrorAction SilentlyContinue
if ($null -ne $tsProc) {
    throw "TaleSpire is currently running. Close TaleSpire before installing into Gale, or rerun with -SkipGale."
}

$GalePluginsDir = Join-Path $GaleProfileDir "BepInEx\plugins"
if (!(Test-Path -LiteralPath $GaleExe -PathType Leaf)) {
    throw "Gale executable not found at $GaleExe"
}

$LegacyPluginDir = Join-Path $GalePluginsDir "LocalDev-$ModName"
if (Test-Path -LiteralPath $LegacyPluginDir) {
    $plugins = Get-Item -LiteralPath $GalePluginsDir
    $legacy = Get-Item -LiteralPath $LegacyPluginDir -Force
    if (!$legacy.PSIsContainer -or $legacy.Parent.FullName -ne $plugins.FullName -or
        $legacy.Name -ne "LocalDev-TSDynamicFoV" -or ($legacy.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected legacy plugin location: $LegacyPluginDir"
    }
    Remove-Item -LiteralPath $legacy.FullName -Recurse -Force
    Write-Host "Removed legacy duplicate folder: $LegacyPluginDir" -ForegroundColor Yellow
}

$InstalledModDir = Join-Path $GalePluginsDir $ModName
$InstalledManifest = Join-Path $InstalledModDir "manifest.json"
$InstalledDll = Join-Path $InstalledModDir $DllFileName

function Test-GaleInstalledMod {
    param(
        [string]$ManifestFile,
        [string]$DllFile,
        [string]$ModDir,
        [string]$ExpectedVersion,
        [string]$ExpectedDllHash,
        [switch]$RequireFreshOrExited,
        [datetime]$SinceUtc,
        [System.Diagnostics.Process]$Process
    )

    if (-not ((Test-Path $ManifestFile) -and (Test-Path $DllFile))) {
        return $false
    }

    try {
        $m = Get-Content $ManifestFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $dllItem = Get-Item $DllFile
        $actualHash = (Get-FileHash -LiteralPath $DllFile -Algorithm SHA256 -ErrorAction Stop).Hash
        if ($m.name -cne $ModName -or $m.version_number -ne $ExpectedVersion -or $actualHash -ne $ExpectedDllHash) {
            return $false
        }

        if ($RequireFreshOrExited) {
            $dirItem = Get-Item $ModDir
            $cutoff = $SinceUtc.AddSeconds(-2)
            $isFresh = ($dllItem.LastWriteTimeUtc -ge $cutoff) -or ($dirItem.LastWriteTimeUtc -ge $cutoff)
            if (-not ($isFresh -or $Process.HasExited)) {
                return $false
            }
        }

        return $true
    }
    catch {
        return $false
    }
}

$galeAlreadyRunning = $null -ne (Get-Process -Name "gale" -ErrorAction SilentlyContinue)
$argList = @("--game", "`"$GameSlug`"", "--profile", "`"$ProfileName`"", "--install", "`"$ZipPath`"")
if (-not $galeAlreadyRunning) {
    $argList += "--no-gui"
}
if ($Launch) {
    $argList += "--launch"
}

Write-Host "=== Importing into Gale ($GameSlug / $ProfileName) ===" -ForegroundColor Cyan
$importStartUtc = (Get-Date).ToUniversalTime()
$proc = Start-Process -FilePath $GaleExe -ArgumentList ($argList -join " ") -PassThru -WindowStyle Hidden
$null = $proc.Handle

$verified = $false
if (-not $galeAlreadyRunning) {
    if (-not $proc.WaitForExit(20000)) {
        throw "Gale CLI timed out after 20 seconds."
    }
    if ($proc.ExitCode -ne 0) {
        throw "Gale CLI exited with code $($proc.ExitCode)"
    }

    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if (Test-GaleInstalledMod -ManifestFile $InstalledManifest -DllFile $InstalledDll -ModDir $InstalledModDir -ExpectedVersion $Version -ExpectedDllHash $BuiltDllHash) {
            $verified = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
}
else {
    try {
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
            if (Test-GaleInstalledMod -ManifestFile $InstalledManifest -DllFile $InstalledDll -ModDir $InstalledModDir -ExpectedVersion $Version -ExpectedDllHash $BuiltDllHash -RequireFreshOrExited -SinceUtc $importStartUtc -Process $proc) {
                $verified = $true
                Start-Sleep -Milliseconds 500
                break
            }
            Start-Sleep -Milliseconds 250
        }
    }
    finally {
        if (-not $proc.HasExited) {
            try { $proc.Kill() } catch { }
        }
    }
}

if (-not $verified) {
    throw "Gale import completed but '$InstalledModDir' did not update to v$Version ($BuiltDllLength bytes)."
}

Write-Host "Verified Gale profile '$ProfileName' updated to $ModName v$Version ($BuiltDllLength bytes)." -ForegroundColor Green
