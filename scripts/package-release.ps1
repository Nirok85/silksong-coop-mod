# Builds the release artifacts for the Silksong Co-op mod on Windows.
#
# Usage:
#   pwsh ./scripts/package-release.ps1 -ManagedDir "<game_dir>\Hollow Knight Silksong_Data\Managed"
#   pwsh ./scripts/package-release.ps1 -ManagedDir ... -BepInExZip /path/to/BepInEx_x64_5.4.21.0.zip
#   pwsh ./scripts/package-release.ps1 -ManagedDir ... -SkipBundle
#
# Produces in dist/ (or -OutputDir):
#   SilksongCoop_v<version>.zip              -- Windows, self-contained (BepInEx 5.4.21 x64)
#   SilksongCoop_v<version>_plugin-only.zip  -- plugin DLLs only (Linux/macOS or existing BepInEx)
#   SilksongCoop_v<version>_Thunderstore.zip -- Thunderstore package (mod manager format)
#
# The version is read from src/SilksongCoop.Mod/SilksongCoop.Mod.csproj.
[CmdletBinding()]
param(
    [string]$ManagedDir = $env:ManagedDir,
    [string]$OutputDir = '',
    [string]$BepInExZip = $env:BEPINEX_ZIP,
    [string]$BepInExSha256 = $env:BEPINEX_SHA256,
    [switch]$SkipBundle,
    [switch]$AllowUnpinnedBepInEx,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# $PSScriptRoot is empty when the script is invoked via `powershell -File`, so it must
# not be used in a parameter default. Resolve the output directory here instead.
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root 'dist'
}
$bepInExVersion = '5.4.21'
$bepInExUrl = "https://github.com/BepInEx/BepInEx/releases/download/v$bepInExVersion/BepInEx_x64_$bepInExVersion.0.zip"
# SHA-256 of the official BepInEx_x64_5.4.21.0.zip release asset. Used only when the
# script downloads the archive itself; a caller-provided -BepInExZip must be pinned
# explicitly with -BepInExSha256/BEPINEX_SHA256.
$defaultBepInExSha256 = '2AF69FE0AAF821E95C4CD3E4D53860E667C54648F97DCA6F971A5BCD3C22AA34'

function Get-ProjectVersion {
    param([string]$Path)
    [xml]$project = Get-Content -Path $Path -Raw -Encoding UTF8
    $entry = $project.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1
    if (-not $entry -or -not $entry.Version) {
        throw "Could not read <Version> from $Path"
    }
    return [string]$entry.Version
}

function Assert-File {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing required file: $Path"
    }
}

function Assert-SafeZip {
    param([string]$Path)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $seen = [System.Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            $canonical = $name.TrimEnd('/')
            $segments = $canonical.Split('/')
            $mode = ($entry.ExternalAttributes -shr 16) -band 0xF000
            $unsafe = $name.Contains('\') -or $segments -contains '' -or ($segments | Where-Object {
                $_ -eq '.' -or $_ -eq '..' -or
                $_ -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)' -or
                $_ -match '[<>:"|?*\x00-\x1F]|[. ]$'
            })
            if ($unsafe -or $mode -notin @(0, 0x8000, 0x4000)) {
                throw "Unsafe entry in $Path`: $name"
            }
            if ($seen.ContainsKey($canonical)) {
                throw "Duplicate entry in $Path`: $name"
            }
            $seen.Add($canonical, $name.EndsWith('/'))
        }
        foreach ($name in $seen.Keys) {
            $ancestor = $name
            while (($slash = $ancestor.LastIndexOf('/')) -ge 0) {
                $ancestor = $ancestor.Substring(0, $slash)
                if ($seen.ContainsKey($ancestor) -and -not $seen[$ancestor]) {
                    throw "File used as directory in $Path`: $ancestor"
                }
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

# Compress-Archive on Windows stores backslashes in entry names, which some Unix
# extractors treat as literal filename characters. Build the archive explicitly so
# every entry uses the ZIP-standard forward slash.
function New-PortableZip {
    param([string]$SourceDir, [string]$DestinationPath)

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    if (Test-Path -LiteralPath $DestinationPath) {
        Remove-Item -LiteralPath $DestinationPath -Force
    }

    $source = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd('\', '/')
    $archive = [System.IO.Compression.ZipFile]::Open(
        $DestinationPath,
        [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem -LiteralPath $source -Recurse -File
        foreach ($file in $files) {
            $relative = $file.FullName.Substring($source.Length).TrimStart('\', '/').Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                $file.FullName,
                $relative,
                [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Write-ChecksumManifest {
    param([string]$Directory, [string]$Version, [string[]]$Files)

    $hashes = Get-FileHash $Files -Algorithm SHA256
    $hashes |
        Select-Object @{ Name = 'File'; Expression = { Split-Path $_.Path -Leaf } }, Hash |
        Format-Table -AutoSize

    $manifest = Join-Path $Directory "SilksongCoop_v${Version}_SHA256SUMS.txt"
    $hashes | ForEach-Object {
        "$($_.Hash.ToLowerInvariant())  $(Split-Path $_.Path -Leaf)"
    } | Set-Content -LiteralPath $manifest -Encoding ASCII
    Write-Host "  -> $manifest"
}

function Copy-ModPluginFiles {
    param(
        [string]$DestinationDir,
        [string]$Version,
        [string]$ModDllPath,
        [string]$CoreDllPath,
        [string]$ModPdbPath,
        [string]$CorePdbPath
    )

    if (-not (Test-Path -LiteralPath $DestinationDir -PathType Container)) {
        New-Item -ItemType Directory -Path $DestinationDir -Force | Out-Null
    }

    Copy-Item $ModDllPath (Join-Path $DestinationDir 'SilksongCoop.Mod.dll')
    Copy-Item $CoreDllPath (Join-Path $DestinationDir 'SilksongCoop.Core.dll')
    Copy-Item $ModPdbPath (Join-Path $DestinationDir 'SilksongCoop.Mod.pdb')
    Copy-Item $CorePdbPath (Join-Path $DestinationDir 'SilksongCoop.Core.pdb')
    Copy-Item (Join-Path $root 'assets\com.silksong.coop.cfg.example') (Join-Path $DestinationDir 'com.silksong.coop.cfg.example')

    foreach ($doc in @('README.md', 'README.ru.md', 'CHANGELOG.md')) {
        $path = Join-Path $root $doc
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            Copy-Item -LiteralPath $path -Destination $DestinationDir
        }
    }

    $installTemplate = Join-Path $root 'assets\INSTALL.txt'
    if (Test-Path -LiteralPath $installTemplate -PathType Leaf) {
        $install = Get-Content -LiteralPath $installTemplate -Raw -Encoding UTF8
        $install = $install.Replace('__VERSION__', $Version)
        [System.IO.File]::WriteAllText((Join-Path $DestinationDir 'INSTALL.txt'), $install, (New-Object System.Text.UTF8Encoding($false)))
    }
}

if ([string]::IsNullOrWhiteSpace($ManagedDir)) {
    throw 'ManagedDir is not set. Pass -ManagedDir or set the ManagedDir environment variable.'
}

$version = Get-ProjectVersion (Join-Path $root 'src\SilksongCoop.Mod\SilksongCoop.Mod.csproj')
Write-Host "==> Building Silksong Co-op $version" -ForegroundColor Cyan
Write-Host "    Managed: $ManagedDir"

$buildArgs = @(
    (Join-Path $root 'SilksongCoop.sln'),
    '-c', 'Release',
    "-p:ManagedDir=$ManagedDir",
    '-p:TreatWarningsAsErrors=true'
)
if ($NoRestore) { $buildArgs += '--no-restore' }

& dotnet build @buildArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

$modBin = Join-Path $root 'src\SilksongCoop.Mod\bin\Release\netstandard2.1'
$coreBin = Join-Path $root 'src\SilksongCoop.Core\bin\Release\netstandard2.1'
$modDll = Join-Path $modBin 'SilksongCoop.Mod.dll'
$coreDll = Join-Path $coreBin 'SilksongCoop.Core.dll'
$modPdb = Join-Path $modBin 'SilksongCoop.Mod.pdb'
$corePdb = Join-Path $coreBin 'SilksongCoop.Core.pdb'
Assert-File $modDll
Assert-File $coreDll
Assert-File $modPdb
Assert-File $corePdb
Assert-File (Join-Path $root 'assets\com.silksong.coop.cfg.example')
Assert-File (Join-Path $root 'assets\manifest.json')
Assert-File (Join-Path $root 'assets\icon.png')

if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}
$OutputDir = (Resolve-Path $OutputDir).Path

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("silksong-coop-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null

try {
    # ---------------- plugin-only package ----------------
    $plugin = Join-Path $work 'plugin'
    $pluginModDir = Join-Path $plugin 'BepInEx\plugins\SilksongCoop'
    Copy-ModPluginFiles -DestinationDir $pluginModDir -Version $version -ModDllPath $modDll -CoreDllPath $coreDll -ModPdbPath $modPdb -CorePdbPath $corePdb
    Copy-Item (Join-Path $root 'LICENSE') $pluginModDir
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') $pluginModDir
    Copy-Item (Join-Path $root 'LICENSES') (Join-Path $pluginModDir 'LICENSES') -Recurse

    $pluginZip = Join-Path $OutputDir "SilksongCoop_v${version}_plugin-only.zip"
    New-PortableZip -SourceDir $plugin -DestinationPath $pluginZip
    Write-Host "  -> $pluginZip"

    # ---------------- Thunderstore package ----------------
    $thunderstore = Join-Path $work 'thunderstore'
    $thunderstoreModDir = Join-Path $thunderstore 'plugins\SilksongCoop'
    New-Item -ItemType Directory -Path $thunderstoreModDir -Force | Out-Null

    Copy-Item $modDll (Join-Path $thunderstoreModDir 'SilksongCoop.Mod.dll')
    Copy-Item $coreDll (Join-Path $thunderstoreModDir 'SilksongCoop.Core.dll')
    Copy-Item $modPdb (Join-Path $thunderstoreModDir 'SilksongCoop.Mod.pdb')
    Copy-Item $corePdb (Join-Path $thunderstoreModDir 'SilksongCoop.Core.pdb')
    Copy-Item (Join-Path $root 'assets\com.silksong.coop.cfg.example') (Join-Path $thunderstoreModDir 'com.silksong.coop.cfg.example')

    $manifestRaw = Get-Content -LiteralPath (Join-Path $root 'assets\manifest.json') -Raw -Encoding UTF8
    $manifestJson = $manifestRaw | ConvertFrom-Json
    $manifestJson.version_number = $version
    $manifestUpdated = $manifestJson | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText((Join-Path $thunderstore 'manifest.json'), $manifestUpdated, (New-Object System.Text.UTF8Encoding($false)))

    Copy-Item (Join-Path $root 'assets\icon.png') (Join-Path $thunderstore 'icon.png')
    Copy-Item (Join-Path $root 'README.md') (Join-Path $thunderstore 'README.md')
    Copy-Item (Join-Path $root 'CHANGELOG.md') (Join-Path $thunderstore 'CHANGELOG.md')
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $thunderstore 'LICENSE')

    $thunderstoreZip = Join-Path $OutputDir "SilksongCoop_v${version}_Thunderstore.zip"
    New-PortableZip -SourceDir $thunderstore -DestinationPath $thunderstoreZip
    Write-Host "  -> $thunderstoreZip"

    if ($SkipBundle) {
        Write-Host '==> -SkipBundle: self-contained package skipped' -ForegroundColor Yellow
        Write-Host '==> SHA256' -ForegroundColor Cyan
        Write-ChecksumManifest -Directory $OutputDir -Version $version -Files @($pluginZip, $thunderstoreZip)
        return
    }

    # ---------------- self-contained (Windows) package ----------------
    $bepInExWasProvided = -not [string]::IsNullOrWhiteSpace($BepInExZip)
    if (-not $bepInExWasProvided) {
        $cachedZip = Join-Path $root '.cache\BepInEx_x64_5.4.21.0.zip'
        if (Test-Path -LiteralPath $cachedZip -PathType Leaf) {
            $BepInExZip = $cachedZip
            Write-Host '==> Using cached BepInEx 5.4.21 package' -ForegroundColor Cyan
        }
        else {
            $BepInExZip = Join-Path $work "BepInEx_x64_$bepInExVersion.0.zip"
            Write-Host "==> Downloading BepInEx $bepInExVersion" -ForegroundColor Cyan
            Invoke-WebRequest -Uri $bepInExUrl -OutFile $BepInExZip -UseBasicParsing
        }
    }
    Assert-File $BepInExZip

    $bepInExHash = (Get-FileHash -LiteralPath $BepInExZip -Algorithm SHA256).Hash
    Write-Host "    BepInEx SHA256: $bepInExHash"

    $expectedBepInExHash = if (-not [string]::IsNullOrWhiteSpace($BepInExSha256)) {
        $BepInExSha256
    }
    elseif (-not $bepInExWasProvided) {
        $defaultBepInExSha256
    }
    elseif ($AllowUnpinnedBepInEx) {
        ''
    }
    else {
        throw 'A caller-provided -BepInExZip requires -BepInExSha256 (or BEPINEX_SHA256). Use -AllowUnpinnedBepInEx only for local tests, never for a release.'
    }

    if (-not [string]::IsNullOrWhiteSpace($expectedBepInExHash)) {
        if ($bepInExHash -ne $expectedBepInExHash.ToUpperInvariant()) {
            throw "BepInEx SHA256 mismatch: expected $($expectedBepInExHash.ToUpperInvariant()), got $bepInExHash"
        }
        Write-Host '  [ok]   BepInEx SHA256 matches the pinned value'
    }
    else {
        Write-Host '  [warn] BepInEx SHA256 is not pinned (-AllowUnpinnedBepInEx); do not publish this archive' -ForegroundColor Yellow
    }

    Assert-SafeZip $BepInExZip

    $win = Join-Path $work 'win'
    New-Item -ItemType Directory -Path $win -Force | Out-Null
    Expand-Archive -Path $BepInExZip -DestinationPath $win -Force

    # Strip XML documentation files from BepInEx core
    $coreXmls = Get-ChildItem -Path (Join-Path $win 'BepInEx\core') -Filter '*.xml' -File -ErrorAction SilentlyContinue
    foreach ($xml in $coreXmls) {
        Remove-Item -LiteralPath $xml.FullName -Force
    }

    # Remove duplicate BepInEx changelog if present
    $bepChangelog = Join-Path $win 'changelog.txt'
    if (Test-Path -LiteralPath $bepChangelog -PathType Leaf) {
        Remove-Item -LiteralPath $bepChangelog -Force
    }

    # Ensure no active config exists in staging
    $activeCfg = Join-Path $win 'BepInEx\config\com.silksong.coop.cfg'
    if (Test-Path -LiteralPath $activeCfg -PathType Leaf) {
        Remove-Item -LiteralPath $activeCfg -Force
    }

    # Copy mod plugin files into BepInEx/plugins/SilksongCoop
    $winModDir = Join-Path $win 'BepInEx\plugins\SilksongCoop'
    Copy-ModPluginFiles -DestinationDir $winModDir -Version $version -ModDllPath $modDll -CoreDllPath $coreDll -ModPdbPath $modPdb -CorePdbPath $corePdb

    # Root of full ZIP contains only loader files (winhttp.dll, doorstop_config.ini, LICENSE, THIRD-PARTY-NOTICES.md, LICENSES/)
    Copy-Item (Join-Path $root 'LICENSE') $win
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') $win
    Copy-Item (Join-Path $root 'LICENSES') (Join-Path $win 'LICENSES') -Recurse

    $fullZip = Join-Path $OutputDir "SilksongCoop_v$version.zip"
    New-PortableZip -SourceDir $win -DestinationPath $fullZip
    Write-Host "  -> $fullZip"

    Write-Host '==> SHA256' -ForegroundColor Cyan
    Write-ChecksumManifest -Directory $OutputDir -Version $version -Files @($pluginZip, $fullZip, $thunderstoreZip)
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host '==> Done' -ForegroundColor Green
