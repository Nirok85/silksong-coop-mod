# Verifies release archives and their SHA-256 manifest before publishing.
#
# Usage:
#   pwsh ./scripts/verify-artifacts.ps1
#   pwsh ./scripts/verify-artifacts.ps1 -Version 4.0.1
#   pwsh ./scripts/verify-artifacts.ps1 -Version 4.0.1 -Directory dist/4.0.1
#
# Checks:
#   - all three archives (full, plugin-only, Thunderstore) and the manifest exist;
#   - every manifest hash matches the file on disk;
#   - user mod files are in BepInEx/plugins/SilksongCoop/ for full and plugin-only archives;
#   - Thunderstore archive has manifest.json, 256x256 icon.png, user docs, and plugins/SilksongCoop/ layout;
#   - matching portable PDBs are present with local build machine paths scrubbed;
#   - active com.silksong.coop.cfg is excluded from all archives;
#   - example config template com.silksong.coop.cfg.example is bundled in plugin directory;
#   - root of full archive contains only loader/license files;
#   - Thunderstore archive contains no loader files and has valid manifest schema;
#   - no internal engineering docs, ROADMAP.md, duplicate changelogs, or core XMLs in archives;
#   - archive paths are safe and unique on Windows;
#   - no proprietary game assemblies leaked into any archive;
#   - unpacking archives over existing installation preserves user config (SHA-256 unchanged).
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Directory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if ([string]::IsNullOrWhiteSpace($Directory)) {
    # Both package scripts write directly to dist/ by default.
    $Directory = Join-Path $root 'dist'
}
$Directory = (Resolve-Path -LiteralPath $Directory).Path

$projectPath = Join-Path $root 'src/SilksongCoop.Mod/SilksongCoop.Mod.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw -Encoding UTF8
$projectVersion = [string]$project.Project.PropertyGroup.Version | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($projectVersion)) {
    throw "Unable to read project version from $projectPath"
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $projectVersion
}
elseif ($Version -ne $projectVersion) {
    throw "Artifact version $Version does not match project version $projectVersion"
}

$failures = New-Object System.Collections.Generic.List[string]

function Check {
    param([bool]$Condition, [string]$Message)
    if ($Condition) {
        Write-Host "  [ok]   $Message" -ForegroundColor Green
    }
    else {
        Write-Host "  [FAIL] $Message" -ForegroundColor Red
        $failures.Add($Message)
    }
}

$fullZip = Join-Path $Directory "SilksongCoop_v${Version}.zip"
$pluginZip = Join-Path $Directory "SilksongCoop_v${Version}_plugin-only.zip"
$thunderstoreZip = Join-Path $Directory "SilksongCoop_v${Version}_Thunderstore.zip"
if (-not (Test-Path -LiteralPath $thunderstoreZip)) {
    $altTs = Join-Path $Directory "SilksongCoop_v${Version}_thunderstore.zip"
    if (Test-Path -LiteralPath $altTs) {
        $thunderstoreZip = $altTs
    }
}
$manifest = Join-Path $Directory "SilksongCoop_v${Version}_SHA256SUMS.txt"

Write-Host "==> Expected artifacts ($Version)" -ForegroundColor Cyan
Check (Test-Path -LiteralPath $fullZip) "full archive exists"
Check (Test-Path -LiteralPath $pluginZip) "plugin-only archive exists"
Check (Test-Path -LiteralPath $thunderstoreZip) "Thunderstore archive exists"
Check (Test-Path -LiteralPath $manifest) "SHA-256 manifest exists"

if ($failures.Count -gt 0) {
    Write-Host "Artifact verification failed." -ForegroundColor Red
    exit 1
}

Write-Host '==> SHA-256 manifest' -ForegroundColor Cyan
$expectedNames = @([IO.Path]::GetFileName($fullZip), [IO.Path]::GetFileName($pluginZip), [IO.Path]::GetFileName($thunderstoreZip))
$verifiedNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($line in Get-Content -LiteralPath $manifest -Encoding UTF8) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $match = [regex]::Match($line, '^([0-9A-Fa-f]{64})\s+\*?(.+?)\s*$')
    if (-not $match.Success) {
        Check $false "malformed manifest line: $line"
        continue
    }

    $expected = $match.Groups[1].Value.ToUpperInvariant()
    $name = $match.Groups[2].Value
    if ($expectedNames -cnotcontains $name -or -not $verifiedNames.Add($name)) {
        Check $false "unexpected or duplicate manifest entry: $name"
        continue
    }
    $path = Join-Path $Directory $name
    if (-not (Test-Path -LiteralPath $path)) {
        Check $false "manifest entry missing on disk: $name"
        continue
    }

    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
    Check ($actual -eq $expected) "SHA-256 matches for $name"
}

Check ($verifiedNames.SetEquals([string[]]$expectedNames)) "manifest lists exactly all three expected archives"

Write-Host '==> Archive contents & safety' -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-EntryNames {
    param([string]$ZipPath)
    $zip = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $seen = [System.Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            $canonical = $name.TrimEnd('/')
            $segments = $canonical.Split('/')
            $unsafe = $name.EndsWith('//') -or $segments -contains '' -or ($segments | Where-Object {
                $_ -eq '.' -or $_ -eq '..' -or
                $_ -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)' -or $_ -match '[<>:"|?*\x00-\x1F]|[. ]$'
            })
            $symlink = (($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000
            if ($unsafe -or $symlink) {
                Check $false "unsafe ZIP entry in $([IO.Path]::GetFileName($ZipPath)): $name"
                continue
            }
            if ($seen.ContainsKey($canonical)) {
                Check $false "duplicate ZIP entry in $([IO.Path]::GetFileName($ZipPath)): $name"
                continue
            }
            $seen.Add($canonical, $name.EndsWith("/"))
            $name
        }
        foreach ($name in $seen.Keys) {
            $ancestor = $name
            while (($slash = $ancestor.LastIndexOf('/')) -ge 0) {
                $ancestor = $ancestor.Substring(0, $slash)
                if ($seen.ContainsKey($ancestor) -and -not $seen[$ancestor]) {
                    Check $false "file used as ZIP directory in $([IO.Path]::GetFileName($ZipPath)): $ancestor"
                    break
                }
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

$pluginEntries = Get-EntryNames $pluginZip
$fullEntries = Get-EntryNames $fullZip
$thunderstoreEntries = Get-EntryNames $thunderstoreZip
$allEntries = @($pluginEntries + $fullEntries + $thunderstoreEntries)

Write-Host '==> Config protection checks' -ForegroundColor Cyan
# Reject active config file in all archives
$activeCfgInPlugin = @($pluginEntries | Where-Object { [IO.Path]::GetFileName($_).Equals('com.silksong.coop.cfg', [StringComparison]::OrdinalIgnoreCase) })
$activeCfgInFull = @($fullEntries | Where-Object { [IO.Path]::GetFileName($_).Equals('com.silksong.coop.cfg', [StringComparison]::OrdinalIgnoreCase) })
$activeCfgInThunderstore = @($thunderstoreEntries | Where-Object { [IO.Path]::GetFileName($_).Equals('com.silksong.coop.cfg', [StringComparison]::OrdinalIgnoreCase) })
Check ($activeCfgInPlugin.Count -eq 0) 'plugin-only does not contain active com.silksong.coop.cfg'
Check ($activeCfgInFull.Count -eq 0) 'full archive does not contain active com.silksong.coop.cfg'
Check ($activeCfgInThunderstore.Count -eq 0) 'Thunderstore archive does not contain active com.silksong.coop.cfg'

# Verify config example template in BepInEx/plugins/SilksongCoop/ or plugins/SilksongCoop/
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/com.silksong.coop.cfg.example') 'plugin-only has com.silksong.coop.cfg.example in plugin directory'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/com.silksong.coop.cfg.example') 'full archive has com.silksong.coop.cfg.example in plugin directory'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/com.silksong.coop.cfg.example') 'Thunderstore archive has com.silksong.coop.cfg.example in plugins/SilksongCoop/'

Write-Host '==> Unified ZIP packaging layout checks' -ForegroundColor Cyan
# Plugin-only required entries
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Mod.dll') 'plugin-only has SilksongCoop.Mod.dll in BepInEx/plugins/SilksongCoop/'
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Core.dll') 'plugin-only has SilksongCoop.Core.dll in BepInEx/plugins/SilksongCoop/'
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Mod.pdb') 'plugin-only has matching SilksongCoop.Mod.pdb'
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Core.pdb') 'plugin-only has matching SilksongCoop.Core.pdb'
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/README.md') 'plugin-only has README.md in plugin directory'
Check ($pluginEntries -contains 'BepInEx/plugins/SilksongCoop/CHANGELOG.md') 'plugin-only has CHANGELOG.md in plugin directory'

# Full archive required entries
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Mod.dll') 'full archive has SilksongCoop.Mod.dll in BepInEx/plugins/SilksongCoop/'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Core.dll') 'full archive has SilksongCoop.Core.dll in BepInEx/plugins/SilksongCoop/'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Mod.pdb') 'full archive has matching SilksongCoop.Mod.pdb'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/SilksongCoop.Core.pdb') 'full archive has matching SilksongCoop.Core.pdb'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/README.md') 'full archive has README.md in plugin directory'
Check ($fullEntries -contains 'BepInEx/plugins/SilksongCoop/CHANGELOG.md') 'full archive has CHANGELOG.md in plugin directory'
Check ($fullEntries -contains 'winhttp.dll') 'full archive has injector (winhttp.dll)'
Check ($fullEntries -contains 'doorstop_config.ini') 'full archive has doorstop_config.ini'
Check ($fullEntries -contains 'BepInEx/core/BepInEx.dll') 'full archive has BepInEx core DLL'
Check ($fullEntries -contains 'LICENSE') 'full archive has root LICENSE'
Check ($fullEntries -contains 'THIRD-PARTY-NOTICES.md') 'full archive has root THIRD-PARTY-NOTICES.md'

# Full archive root entries check: root contains only loader/license files and allowed directory prefixes
$allowedFullRootFiles = @('winhttp.dll', 'doorstop_config.ini', 'LICENSE', 'THIRD-PARTY-NOTICES.md')
$fullRootFiles = @($fullEntries | Where-Object { -not $_.Contains('/') })
$unexpectedRootEntries = @($fullRootFiles | Where-Object { $allowedFullRootFiles -cnotcontains $_ })
Check ($unexpectedRootEntries.Count -eq 0) "full archive root contains only allowed loader/license files (unexpected: $($unexpectedRootEntries -join ', '))"

Write-Host '==> Thunderstore package layout checks' -ForegroundColor Cyan
Check ($thunderstoreEntries -contains 'manifest.json') 'Thunderstore archive has root manifest.json'
Check ($thunderstoreEntries -contains 'icon.png') 'Thunderstore archive has root icon.png'
Check ($thunderstoreEntries -contains 'README.md') 'Thunderstore archive has root README.md'
Check ($thunderstoreEntries -contains 'CHANGELOG.md') 'Thunderstore archive has root CHANGELOG.md'
Check ($thunderstoreEntries -contains 'LICENSE') 'Thunderstore archive has root LICENSE'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/SilksongCoop.Mod.dll') 'Thunderstore archive has SilksongCoop.Mod.dll in plugins/SilksongCoop/'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/SilksongCoop.Core.dll') 'Thunderstore archive has SilksongCoop.Core.dll in plugins/SilksongCoop/'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/SilksongCoop.Mod.pdb') 'Thunderstore archive has matching SilksongCoop.Mod.pdb'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/SilksongCoop.Core.pdb') 'Thunderstore archive has matching SilksongCoop.Core.pdb'
Check ($thunderstoreEntries -contains 'plugins/SilksongCoop/com.silksong.coop.cfg.example') 'Thunderstore archive has com.silksong.coop.cfg.example in plugins/SilksongCoop/'

# Prohibited in Thunderstore archive:
# No BepInEx loader files (winhttp.dll, doorstop_config.ini, BepInEx/*)
$bepInExLoaderEntries = @($thunderstoreEntries | Where-Object {
    $_ -like 'BepInEx/*' -or $_ -eq 'winhttp.dll' -or $_ -eq 'doorstop_config.ini'
})
Check ($bepInExLoaderEntries.Count -eq 0) "Thunderstore archive does not contain BepInEx loader files (found: $($bepInExLoaderEntries -join ', '))"

# Thunderstore root entries check: root contains only allowed files
$allowedTsRootFiles = @('manifest.json', 'icon.png', 'README.md', 'CHANGELOG.md', 'LICENSE')
$tsRootFiles = @($thunderstoreEntries | Where-Object { -not $_.Contains('/') })
$unexpectedTsRootEntries = @($tsRootFiles | Where-Object { $allowedTsRootFiles -cnotcontains $_ })
Check ($unexpectedTsRootEntries.Count -eq 0) "Thunderstore archive root contains only allowed files (unexpected: $($unexpectedTsRootEntries -join ', '))"

Write-Host '==> Thunderstore manifest and icon validation' -ForegroundColor Cyan
$tempTsExtractDir = Join-Path ([IO.Path]::GetTempPath()) ("verify-ts-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempTsExtractDir -Force | Out-Null
try {
    $tsArchive = [IO.Compression.ZipFile]::OpenRead($thunderstoreZip)
    try {
        # Validate manifest.json
        $manifestEntry = $tsArchive.GetEntry('manifest.json')
        if ($manifestEntry) {
            $manifestDest = Join-Path $tempTsExtractDir 'manifest.json'
            [IO.Compression.ZipFileExtensions]::ExtractToFile($manifestEntry, $manifestDest, $true)
            $manifestContent = [IO.File]::ReadAllText($manifestDest, [Text.Encoding]::UTF8)
            $manifestJson = $null
            try {
                $manifestJson = $manifestContent | ConvertFrom-Json
            }
            catch {
                Check $false "Thunderstore manifest.json is valid JSON: $_"
            }
            if ($manifestJson) {
                Check ($manifestJson.name -eq 'SilksongCoop') "manifest name is 'SilksongCoop' (got '$($manifestJson.name)')"
                Check ($manifestJson.version_number -eq $Version) "manifest version_number matches project version $Version (got '$($manifestJson.version_number)')"
                Check (-not [string]::IsNullOrWhiteSpace($manifestJson.website_url)) "manifest website_url is populated"
                Check (-not [string]::IsNullOrWhiteSpace($manifestJson.description) -and $manifestJson.description.Length -le 250) "manifest description is <= 250 characters (length: $($manifestJson.description.Length))"
                Check ($manifestJson.dependencies -contains 'BepInEx-BepInExPack-5.4.2100') "manifest dependencies include 'BepInEx-BepInExPack-5.4.2100'"
            }
        }
        else {
            Check $false "manifest.json found in Thunderstore archive"
        }

        # Validate icon.png
        $iconEntry = $tsArchive.GetEntry('icon.png')
        if ($iconEntry) {
            $iconDest = Join-Path $tempTsExtractDir 'icon.png'
            [IO.Compression.ZipFileExtensions]::ExtractToFile($iconEntry, $iconDest, $true)
            $iconBytes = [IO.File]::ReadAllBytes($iconDest)
            
            # Check file size < 256 KB (262,144 bytes)
            Check ($iconBytes.Length -lt 262144) "icon.png size is under 256 KB (actual: $($iconBytes.Length) bytes)"

            # Check PNG signature
            $isPng = ($iconBytes.Length -ge 24) -and
                     ($iconBytes[0] -eq 0x89) -and ($iconBytes[1] -eq 0x50) -and
                     ($iconBytes[2] -eq 0x4E) -and ($iconBytes[3] -eq 0x47) -and
                     ($iconBytes[4] -eq 0x0D) -and ($iconBytes[5] -eq 0x0A) -and
                     ($iconBytes[6] -eq 0x1A) -and ($iconBytes[7] -eq 0x0A)
            Check $isPng "icon.png has valid PNG signature"

            # Check IHDR dimensions
            if ($isPng) {
                $ihdrType = [Text.Encoding]::ASCII.GetString($iconBytes[12..15])
                Check ($ihdrType -eq 'IHDR') "icon.png has valid IHDR chunk"
                $width = [System.BitConverter]::ToUInt32($iconBytes[19..16], 0)
                $height = [System.BitConverter]::ToUInt32($iconBytes[23..20], 0)
                Check ($width -eq 256 -and $height -eq 256) "icon.png dimensions are exactly 256x256 (got ${width}x${height})"
            }
        }
        else {
            Check $false "icon.png found in Thunderstore archive"
        }
    }
    finally {
        $tsArchive.Dispose()
    }
}
finally {
    Remove-Item -LiteralPath $tempTsExtractDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host '==> Noise elimination & clean packaging checks' -ForegroundColor Cyan
# Reject internal engineering docs and ROADMAP.md
$internalDocs = @($allEntries | Where-Object {
    $_ -like 'docs/*' -or $_ -like '*/docs/*' -or [IO.Path]::GetFileName($_).Equals('ROADMAP.md', [StringComparison]::OrdinalIgnoreCase)
})
Check ($internalDocs.Count -eq 0) "no internal engineering docs or ROADMAP.md in archives (found: $($internalDocs -join ', '))"

# Reject duplicate changelog.txt
$duplicateChangelogs = @($allEntries | Where-Object {
    [IO.Path]::GetFileName($_).Equals('changelog.txt', [StringComparison]::OrdinalIgnoreCase)
})
Check ($duplicateChangelogs.Count -eq 0) "no duplicate changelog.txt in archives (found: $($duplicateChangelogs -join ', '))"

# Reject BepInEx core/*.xml documentation
$coreXmls = @($allEntries | Where-Object {
    $_ -like 'BepInEx/core/*.xml' -or $_ -like '*/BepInEx/core/*.xml'
})
Check ($coreXmls.Count -eq 0) "no XML documentation files in BepInEx core (found: $($coreXmls -join ', '))"

# Reject proprietary game assemblies
$forbidden = @(
    'Assembly-CSharp.dll',
    'UnityEngine.dll',
    'UnityEngine.CoreModule.dll',
    'TeamCherry.TK2D.dll'
)
$leaked = @(
    $allEntries |
        Where-Object { $forbidden -contains [IO.Path]::GetFileName($_) }
)
Check ($leaked.Count -eq 0) 'no proprietary game assemblies in archives'
foreach ($entry in $leaked) {
    Write-Host "         leaked: $entry" -ForegroundColor Red
}

Write-Host '==> PDB path scrubbing validation' -ForegroundColor Cyan
$tempExtractDir = Join-Path ([IO.Path]::GetTempPath()) ("verify-pdb-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempExtractDir -Force | Out-Null
try {
    foreach ($zipFile in @($pluginZip, $fullZip, $thunderstoreZip)) {
        $zipBase = [IO.Path]::GetFileName($zipFile)
        $archive = [IO.Compression.ZipFile]::OpenRead($zipFile)
        try {
            foreach ($entry in $archive.Entries) {
                if ($entry.FullName.EndsWith('.pdb', [StringComparison]::OrdinalIgnoreCase)) {
                    $destPath = Join-Path $tempExtractDir "$zipBase-$($entry.Name)"
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destPath, $true)
                    
                    $content = [IO.File]::ReadAllText($destPath)
                    $hasHostPath = $content -match '((?<!https?)(?<!ftp)\b[a-zA-Z]:[\\/]|(?i:Users[\\/]|home[\\/]))'
                    Check (-not $hasHostPath) "$($entry.FullName) in $zipBase contains no local build machine paths"
                }
            }
        }
        finally {
            $archive.Dispose()
        }
    }
}
finally {
    Remove-Item -LiteralPath $tempExtractDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host '==> Synthetic config overwrite preservation test' -ForegroundColor Cyan
$syntheticTestDir = Join-Path ([IO.Path]::GetTempPath()) ("verify-synthetic-" + [Guid]::NewGuid().ToString('N'))
try {
    # 1. Setup pre-existing user installation with custom config in BepInEx/config
    $configDir = Join-Path $syntheticTestDir 'BepInEx\config'
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null
    $userConfigFile = Join-Path $configDir 'com.silksong.coop.cfg'
    $customConfigContent = @"
[Gameplay]
ReviveCooldownSeconds = 42
ReviveHealthPercent = 0.99
[Keybinds]
ToggleMenu = F12
[Network]
DefaultUdpPort = 9999
TickRateHz = 60
"@
    [IO.File]::WriteAllText($userConfigFile, $customConfigContent, [Text.Encoding]::UTF8)
    $initialHash = (Get-FileHash -LiteralPath $userConfigFile -Algorithm SHA256).Hash

    # 2. Extract full ZIP over the installation
    Expand-Archive -Path $fullZip -DestinationPath $syntheticTestDir -Force
    $afterFullHash = (Get-FileHash -LiteralPath $userConfigFile -Algorithm SHA256).Hash
    Check ($afterFullHash -eq $initialHash) "unpacking full archive over existing installation preserves com.silksong.coop.cfg (SHA-256 unchanged)"

    # 3. Extract plugin-only ZIP over the installation
    Expand-Archive -Path $pluginZip -DestinationPath $syntheticTestDir -Force
    $afterPluginHash = (Get-FileHash -LiteralPath $userConfigFile -Algorithm SHA256).Hash
    Check ($afterPluginHash -eq $initialHash) "unpacking plugin-only archive over existing installation preserves com.silksong.coop.cfg (SHA-256 unchanged)"

    # 4. Extract Thunderstore ZIP over the installation
    Expand-Archive -Path $thunderstoreZip -DestinationPath $syntheticTestDir -Force
    $afterTsHash = (Get-FileHash -LiteralPath $userConfigFile -Algorithm SHA256).Hash
    Check ($afterTsHash -eq $initialHash) "unpacking Thunderstore archive over existing installation preserves com.silksong.coop.cfg (SHA-256 unchanged)"

    # 5. Verify content was preserved exactly
    $finalContent = [IO.File]::ReadAllText($userConfigFile, [Text.Encoding]::UTF8)
    Check ($finalContent -eq $customConfigContent) "custom configuration content remains identical"
}
finally {
    Remove-Item -LiteralPath $syntheticTestDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    Write-Host "Artifact verification failed with $($failures.Count) error(s)." -ForegroundColor Red
    exit 1
}

Write-Host "Artifact verification passed for $Version." -ForegroundColor Green
