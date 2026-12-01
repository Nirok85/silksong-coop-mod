#Requires -Version 7.2
# Build and validate release packages with real game assemblies.
# Bash delegates to this packager so both entry points use the same layout.
[CmdletBinding()]
param(
    [string]$ManagedDir = $env:ManagedDir,
    [string]$OutputDir,
    [string]$BepInExZip = $env:BEPINEX_ZIP,
    [string]$BepInExSha256 = $env:BEPINEX_SHA256,
    [switch]$SkipBundle,
    [switch]$AllowUnpinnedBepInEx,
    [switch]$NoRestore,
    [string]$NuGetConfig = $env:NUGET_CONFIG,
    [ValidateScript({ $_ -cmatch '^v[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[1-9][0-9]*)?$' })]
    [string]$Tag
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'release-artifact-layout.ps1')

if ([string]::IsNullOrWhiteSpace($ManagedDir) -or
    -not (Test-Path -LiteralPath (Join-Path $ManagedDir 'Assembly-CSharp.dll') -PathType Leaf)) {
    throw 'Release packaging requires -ManagedDir (or ManagedDir) with Assembly-CSharp.dll.'
}
$ManagedDir = (Resolve-Path -LiteralPath $ManagedDir).Path
$solution = Join-Path $root 'SilksongCoop.sln'
if (-not $NoRestore) {
    $restore = @('restore', $solution, '--locked-mode')
    if ($NuGetConfig) { $restore += @('--configfile', (Resolve-Path -LiteralPath $NuGetConfig).Path) }
    & dotnet @restore
    if ($LASTEXITCODE -ne 0) { throw "Locked restore failed: $LASTEXITCODE" }
}
& dotnet build $solution -c Release --no-restore "-p:ManagedDir=$ManagedDir" -p:TreatWarningsAsErrors=true
if ($LASTEXITCODE -ne 0) { throw "Release build failed: $LASTEXITCODE" }

$project = [xml](Get-Content -LiteralPath (Join-Path $root 'src/SilksongCoop.Mod/SilksongCoop.Mod.csproj') -Raw)
$version = [string]($project.Project.PropertyGroup | Where-Object Version | Select-Object -First 1).Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Mod project must declare a three-part release version' }
if ($Tag) {
    $archiveVersion = $Tag.Substring(1)
    if (($archiveVersion -split '-', 2)[0] -cne $version) {
        throw "Release tag $Tag differs from Mod project version $version."
    }
} else {
    $archiveVersion = $version
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $root 'dist' }
$target = [IO.Path]::GetFullPath($OutputDir, (Get-Location).Path)
if ($SkipBundle -and (Test-Path -LiteralPath (Join-Path $target "SilksongCoop_v$archiveVersion.zip"))) {
    throw 'Use a separate output directory for -SkipBundle to avoid mixing package sets.'
}

function New-PortableZip([string]$Source, [string]$Destination) {
    $zip = [IO.Compression.ZipFile]::Open($Destination, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Get-ChildItem -LiteralPath $Source -Recurse -File | Sort-Object FullName | ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($Source, $_.FullName).Replace('\','/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $_.FullName, $relative, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
}

function Write-PackagedReadme([string]$File, [string]$Destination, [string]$Repository, [bool]$Thunderstore) {
    $body = Get-Content -LiteralPath (Join-Path $root $File) -Raw
    $body = $body.Replace('](docs/', "]($Repository/blob/master/docs/")
    $body = $body.Replace('](assets/', "]($Repository/blob/master/assets/")
    $body = $body.Replace('](SECURITY.md)', "]($Repository/blob/master/SECURITY.md)")
    if ($Thunderstore) {
        $body = $body.Replace('](README.ru.md)', "]($Repository/blob/master/README.ru.md)")
        $body = $body.Replace('](THIRD-PARTY-NOTICES.md)', "]($Repository/blob/master/THIRD-PARTY-NOTICES.md)")
    }
    [IO.File]::WriteAllText($Destination, $body)
}

function Get-LoaderArchive([string]$Work) {
    $loaderName = 'BepInEx_x64_5.4.21.0.zip'
    $officialHash = '2AF69FE0AAF821E95C4CD3E4D53860E667C54648F97DCA6F971A5BCD3C22AA34'
    $pin = $BepInExSha256
    $path = $BepInExZip
    if ([string]::IsNullOrWhiteSpace($path)) {
        $path = Join-Path $root ".cache/$loaderName"
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            $path = Join-Path $Work $loaderName
            Invoke-WebRequest -Uri "https://github.com/BepInEx/BepInEx/releases/download/v5.4.21/$loaderName" -OutFile $path
        }
        if (-not $pin) { $pin = $officialHash }
    } elseif (-not $pin -and -not $AllowUnpinnedBepInEx) {
        throw 'A caller-provided BepInEx ZIP requires -BepInExSha256 or BEPINEX_SHA256.'
    }
    if ($pin -and (Get-FileHash -LiteralPath $path).Hash -ne $pin) { throw 'BepInEx SHA-256 mismatch' }
    if (-not $pin) { Write-Warning 'Using an unpinned BepInEx archive for local verification only.' }
    (Resolve-Path -LiteralPath $path).Path
}

$work = New-ReleaseTempDirectory
try {
    $zipDir = Join-Path $work 'artifacts'
    $plugin = Join-Path $work 'plugin'
    $pluginDir = Join-Path $plugin 'BepInEx/plugins/SilksongCoop'
    $ts = Join-Path $work 'thunderstore'
    $tsDir = Join-Path $ts 'plugins/SilksongCoop'
    New-Item -ItemType Directory -Path $zipDir,$pluginDir,$tsDir -Force | Out-Null

    foreach ($file in Get-PluginBinaryNames) {
        $projectName = [IO.Path]::GetFileNameWithoutExtension($file)
        $path = Join-Path $root "src/$projectName/bin/Release/netstandard2.1/$file"
        Copy-Item -LiteralPath $path -Destination $pluginDir
        Copy-Item -LiteralPath $path -Destination $tsDir
    }
    $example = Join-Path $root 'assets/com.silksong.coop.cfg.example'
    Copy-Item -LiteralPath $example -Destination $pluginDir
    Copy-Item -LiteralPath $example -Destination $tsDir
    $install = (Get-Content -LiteralPath (Join-Path $root 'assets/INSTALL.txt') -Raw).Replace('__VERSION__', $version)
    [IO.File]::WriteAllText((Join-Path $pluginDir 'INSTALL.txt'), $install)
    $manifest = Get-Content -LiteralPath (Join-Path $root 'assets/manifest.json') -Raw | ConvertFrom-Json
    $manifest.version_number = $version
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $ts 'manifest.json') -Encoding utf8
    Write-PackagedReadme 'README.md' (Join-Path $pluginDir 'README.md') $manifest.website_url $false
    Write-PackagedReadme 'README.ru.md' (Join-Path $pluginDir 'README.ru.md') $manifest.website_url $false
    Write-PackagedReadme 'README.md' (Join-Path $ts 'README.md') $manifest.website_url $true
    Copy-Item -LiteralPath (Join-Path $root 'assets/icon.png') -Destination $ts
    foreach ($file in @('CHANGELOG.md', 'LICENSE')) {
        $path = Join-Path $root $file
        Copy-Item -LiteralPath $path -Destination $pluginDir
        Copy-Item -LiteralPath $path -Destination $ts
    }
    Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $pluginDir
    Copy-Item -LiteralPath (Join-Path $root 'LICENSES') -Destination $pluginDir -Recurse

    New-PortableZip $plugin (Join-Path $zipDir "SilksongCoop_v${archiveVersion}_plugin-only.zip")
    New-PortableZip $ts (Join-Path $zipDir "SilksongCoop_v${archiveVersion}_Thunderstore.zip")
    if (-not $SkipBundle) {
        $win = Join-Path $work 'win'
        $loaderPath = Get-LoaderArchive $work
        $loader = [IO.Compression.ZipFile]::OpenRead($loaderPath)
        try {
            $entries = @(Get-SafeZipFiles $loader)
            foreach ($name in Get-BundledLoaderNames) {
                $entry = $entries | Where-Object FullName -CEQ $name
                if (-not $entry) { throw "BepInEx archive is missing $name" }
                $destination = Join-Path $win $name
                New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination)
            }
        } finally { $loader.Dispose() }
        $destination = Join-Path $win 'BepInEx/plugins'
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        Copy-Item -LiteralPath $pluginDir -Destination $destination -Recurse
        New-PortableZip $win (Join-Path $zipDir "SilksongCoop_v$archiveVersion.zip")
    }

    $names = @(Get-ReleaseArchiveNames $archiveVersion (-not $SkipBundle))
    $sums = "SilksongCoop_v${archiveVersion}_SHA256SUMS.txt"
    $names | ForEach-Object {
        $hash = (Get-FileHash -LiteralPath (Join-Path $zipDir $_)).Hash.ToLowerInvariant()
        "$hash  $_"
    } | Set-Content -LiteralPath (Join-Path $zipDir $sums) -Encoding ascii
    & (Join-Path $PSScriptRoot 'verify-artifacts.ps1') -Version $archiveVersion -Directory $zipDir -SkipBundle:$SkipBundle
    if ($LASTEXITCODE -ne 0) { throw 'Artifact verification failed' }

    New-Item -ItemType Directory -Path $target -Force | Out-Null
    foreach ($file in ($names + $sums)) {
        Copy-Item -LiteralPath (Join-Path $zipDir $file) -Destination $target -Force
        Write-Host "  -> $(Join-Path $target $file)"
    }
} finally {
    Remove-ReleaseTempDirectory $work
}
