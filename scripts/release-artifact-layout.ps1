# Shared rules for staging and verifying the release archives.
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-ReleaseArchiveNames([string]$Version, [bool]$IncludeBundle) {
    if ($IncludeBundle) { "SilksongCoop_v$Version.zip" }
    "SilksongCoop_v${Version}_plugin-only.zip"
    "SilksongCoop_v${Version}_Thunderstore.zip"
}

function Get-PluginBinaryNames {
    'SilksongCoop.Mod.dll'
    'SilksongCoop.Core.dll'
    'SilksongCoop.Mod.pdb'
    'SilksongCoop.Core.pdb'
}

function Get-PluginPayloadNames([string]$Root) {
    Get-PluginBinaryNames
    'com.silksong.coop.cfg.example'
    'README.md'
    'README.ru.md'
    'CHANGELOG.md'
    'INSTALL.txt'
    'LICENSE'
    'THIRD-PARTY-NOTICES.md'
    $licenses = Join-Path $Root 'LICENSES'
    Get-ChildItem -LiteralPath $licenses -Recurse -File | ForEach-Object {
        'LICENSES/' + [IO.Path]::GetRelativePath($licenses, $_.FullName).Replace('\','/')
    }
}

function Get-BundledLoaderNames {
    'winhttp.dll'
    'doorstop_config.ini'
    foreach ($name in @(
        '0Harmony', '0Harmony20', 'BepInEx', 'BepInEx.Harmony', 'BepInEx.Preloader',
        'HarmonyXInterop', 'Mono.Cecil', 'Mono.Cecil.Mdb', 'Mono.Cecil.Pdb', 'Mono.Cecil.Rocks',
        'MonoMod.RuntimeDetour', 'MonoMod.Utils'
    )) {
        "BepInEx/core/$name.dll"
    }
}

function Get-SafeZipFiles([IO.Compression.ZipArchive]$Archive) {
    $seen = [Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Archive.Entries) {
        $name = $entry.FullName
        $path = $name.TrimEnd('/')
        $parts = $path.Split('/')
        $mode = ($entry.ExternalAttributes -shr 16) -band 0xF000
        if ($name.Contains('\') -or $name.EndsWith('//') -or $parts -contains '' -or
            $mode -notin @(0, 0x8000, 0x4000) -or
            ($mode -eq 0x4000 -and -not $name.EndsWith('/')) -or
            ($parts | Where-Object {
                $_ -in @('.', '..') -or $_ -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)' -or
                $_ -match '[<>:"|?*\x00-\x1F]|[. ]$'
            })) {
            throw "Invalid ZIP path or entry type: $name"
        }
        $directory = $name.EndsWith('/')
        if (-not $seen.TryAdd($path, $directory)) { throw "Duplicate ZIP path: $name" }
    }

    foreach ($name in $seen.Keys) {
        $ancestor = $name
        while (($slash = $ancestor.LastIndexOf('/')) -ge 0) {
            $ancestor = $ancestor.Substring(0, $slash)
            if ($seen.ContainsKey($ancestor) -and -not $seen[$ancestor]) {
                throw "ZIP path uses a file as a directory: $ancestor"
            }
        }
    }
    $Archive.Entries | Where-Object { -not $_.FullName.EndsWith('/') }
}

function New-ReleaseTempDirectory {
    $temp = [IO.Path]::GetTempPath()
    $path = Join-Path $temp ('silksong-release-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($path).FullName
}

function Remove-ReleaseTempDirectory([string]$Directory) {
    $path = (Resolve-Path -LiteralPath $Directory).Path
    $temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
    if ([IO.Path]::GetDirectoryName($path) -ne $temp.TrimEnd([IO.Path]::DirectorySeparatorChar) -or
        [IO.Path]::GetFileName($path) -cnotmatch '^silksong-release-[a-f0-9]{32}$' -or
        ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to clean unexpected staging directory: $path"
    }
    Remove-Item -LiteralPath $path -Recurse -Force
}
