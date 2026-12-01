# Verifies release archives, managed metadata, symbols, and config preservation.
[CmdletBinding()]
param(
    [ValidateScript({ $_ -cmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[1-9][0-9]*)?$' })]
    [string]$Version,
    [string]$Directory,
    [switch]$SkipBundle,
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string]$ExpectedCommit
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'release-artifact-layout.ps1')
. (Join-Path $PSScriptRoot 'release-binary-metadata.ps1')
# Tag-driven verification must work from a checkout at a different version.
if ([string]::IsNullOrWhiteSpace($Version)) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $root 'src/SilksongCoop.Mod/SilksongCoop.Mod.csproj') -Raw)
    $Version = [string]($project.Project.PropertyGroup | Where-Object Version | Select-Object -First 1).Version
}
$binaryVersion = ($Version -split '-', 2)[0]
if ([string]::IsNullOrWhiteSpace($Directory)) { $Directory = Join-Path $root 'dist' }
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$archiveNames = @(Get-ReleaseArchiveNames $Version (-not $SkipBundle))
$manifestName = "SilksongCoop_v${Version}_SHA256SUMS.txt"
$actualArchives = @(Get-ChildItem -LiteralPath $Directory -Filter '*.zip' -File | ForEach-Object Name)
if ($actualArchives.Count -ne $archiveNames.Count -or
    @($actualArchives | Where-Object { $archiveNames -cnotcontains $_ }).Count) {
    throw 'The verification directory must contain exactly the expected release ZIPs.'
}
$checksumManifest = Join-Path $Directory $manifestName

$verified = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($line in Get-Content -LiteralPath $checksumManifest) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+\*?(\S+)$') { throw 'Malformed SHA-256 manifest line' }
    $hash = $Matches[1]
    $name = $Matches[2]
    if ($archiveNames -cnotcontains $name -or -not $verified.Add($name)) {
        throw "Unexpected or duplicate SHA-256 manifest entry: $name"
    }
    if ((Get-FileHash -LiteralPath (Join-Path $Directory $name)).Hash -ne $hash) {
        throw "SHA-256 mismatch: $name"
    }
}
if (-not $verified.SetEquals([string[]]$archiveNames)) { throw 'SHA-256 manifest is missing an expected archive' }

function Assert-ThunderstoreMetadata([IO.Compression.ZipArchive]$Archive) {
    $reader = [IO.StreamReader]::new($Archive.GetEntry('manifest.json').Open())
    try { $metadata = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    $template = Get-Content -LiteralPath (Join-Path $root 'assets/manifest.json') -Raw | ConvertFrom-Json
    $url = $null
    if ($metadata.name -cne 'SilksongCoop' -or $metadata.version_number -cne $binaryVersion -or
        -not [Uri]::TryCreate([string]$metadata.website_url, [UriKind]::Absolute, [ref]$url) -or
        $url.Scheme -ne 'https' -or
        $metadata.description -isnot [string] -or [string]::IsNullOrWhiteSpace($metadata.description) -or
        $metadata.description.Length -gt 250 -or
        $metadata.dependencies -isnot [array] -or $metadata.dependencies.Count -ne $template.dependencies.Count) {
        throw 'Invalid Thunderstore manifest'
    }
    foreach ($dependency in $metadata.dependencies) {
        if ($dependency -isnot [string] -or $dependency -cnotmatch '^[A-Za-z0-9_]+-[A-Za-z0-9_]+-\d+\.\d+\.\d+$' -or
            $template.dependencies -cnotcontains $dependency) {
            throw "Unexpected Thunderstore dependency: $dependency"
        }
    }
    if (@($metadata.dependencies | Sort-Object -Unique).Count -ne $template.dependencies.Count) {
        throw 'Duplicate Thunderstore dependency'
    }

    $icon = $Archive.GetEntry('icon.png')
    if ($icon.Length -gt 262144) { throw 'Thunderstore icon exceeds 256 KiB' }
    $reader = [IO.BinaryReader]::new($icon.Open())
    try { $header = $reader.ReadBytes(24) } finally { $reader.Dispose() }
    if ($header.Length -ne 24 -or [BitConverter]::ToString($header, 0, 8) -ne '89-50-4E-47-0D-0A-1A-0A' -or
        [BitConverter]::ToString($header, 8, 16) -ne '00-00-00-0D-49-48-44-52-00-00-01-00-00-00-01-00') {
        throw 'Thunderstore icon must have a valid 256×256 PNG header'
    }
}

$manualPayload = @(Get-PluginPayloadNames $root | ForEach-Object { "BepInEx/plugins/SilksongCoop/$_" })
$thunderPayload = @(Get-PluginBinaryNames | ForEach-Object { "plugins/SilksongCoop/$_" }) + @(
    'plugins/SilksongCoop/com.silksong.coop.cfg.example', 'manifest.json', 'icon.png', 'README.md', 'CHANGELOG.md', 'LICENSE'
)
$referenceHashes = @{}
$stage = New-ReleaseTempDirectory
try {
    $install = Join-Path $stage 'install'
    $configDir = Join-Path $install 'BepInEx/config'
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null
    $config = Join-Path $configDir 'com.silksong.coop.cfg'
    Set-Content -LiteralPath $config -Value "[Gameplay]`nSyncQuestFlags = false" -Encoding utf8
    $configHash = (Get-FileHash -LiteralPath $config).Hash

    foreach ($name in $archiveNames) {
        $path = Join-Path $Directory $name
        $zip = [IO.Compression.ZipFile]::OpenRead($path)
        try {
            $actual = @(Get-SafeZipFiles $zip | ForEach-Object FullName)
            $prefix = 'BepInEx/plugins/SilksongCoop'
            if ($name.EndsWith('_Thunderstore.zip')) {
                $expected = $thunderPayload
                $prefix = 'plugins/SilksongCoop'
            } elseif ($name.EndsWith('_plugin-only.zip')) {
                $expected = $manualPayload
            } else {
                $expected = $manualPayload + @(Get-BundledLoaderNames)
            }
            $unexpected = @($actual | Where-Object { $expected -cnotcontains $_ })
            $missing = @($expected | Where-Object { $actual -cnotcontains $_ })
            if ($unexpected.Count -or $missing.Count) {
                throw "${name}: unexpected [$($unexpected -join ', ')], missing [$($missing -join ', ')]"
            }
            foreach ($file in Get-PluginBinaryNames) {
                $dest = Join-Path $stage $file
                [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("$prefix/$file"), $dest, $true)
                $hash = (Get-FileHash -LiteralPath $dest).Hash
                if ($referenceHashes.ContainsKey($file) -and $referenceHashes[$file] -ne $hash) {
                    throw "$file differs between archives"
                }
                $referenceHashes[$file] = $hash
            }
            foreach ($assembly in @('SilksongCoop.Mod', 'SilksongCoop.Core')) {
                Assert-ReleaseBinary (Join-Path $stage "$assembly.dll") (Join-Path $stage "$assembly.pdb") $binaryVersion $ExpectedCommit
            }
            if ($prefix -ceq 'plugins/SilksongCoop') { Assert-ThunderstoreMetadata $zip }
        } finally { $zip.Dispose() }

        # The archive was validated before extraction into this disposable install.
        [IO.Compression.ZipFile]::ExtractToDirectory($path, $install, $true)
        if ((Get-FileHash -LiteralPath $config).Hash -ne $configHash) {
            throw "$name overwrote the existing mod configuration"
        }
        Write-Host "[ok] $name — layout, DLL metadata, matching symbols and config preservation"
    }
} finally {
    Remove-ReleaseTempDirectory $stage
}
Write-Host "Artifact verification passed for $Version."
exit 0
