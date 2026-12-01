# Pre-release checks for the Silksong Co-op mod.
#
# Usage:
#   pwsh ./scripts/preflight-release.ps1                 # build + tests + consistency checks
#   pwsh ./scripts/preflight-release.ps1 -SkipTests
#   pwsh ./scripts/preflight-release.ps1 -AllowDirty      # while preparing a commit
#
# Exits non-zero on the first failed check so it can gate a release.
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$AllowDirty,
    [switch]$NoRestore,
    [switch]$MetadataOnly,
    [string]$ManagedDir = $env:ManagedDir
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$failures = New-Object System.Collections.Generic.List[string]

function Read-ProjectVersion {
    param([string]$RelativePath)
    [xml]$project = Get-Content -Path (Join-Path $root $RelativePath) -Raw -Encoding UTF8
    $entry = $project.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1
    if (-not $entry -or -not $entry.Version) {
        throw "Could not read <Version> from $RelativePath"
    }
    return [string]$entry.Version
}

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

Write-Host '==> Version consistency' -ForegroundColor Cyan
$modVersion = Read-ProjectVersion 'src\SilksongCoop.Mod\SilksongCoop.Mod.csproj'
$coreVersion = Read-ProjectVersion 'src\SilksongCoop.Core\SilksongCoop.Core.csproj'
$pluginSource = Get-Content (Join-Path $root 'src\SilksongCoop.Mod\SilksongCoopPlugin.cs') -Raw -Encoding UTF8
$pluginMatch = [regex]::Match($pluginSource, 'PluginVersion\s*=\s*"([^"]+)"')

Write-Host "  project version: $modVersion"
Check ($modVersion -eq $coreVersion) "Core csproj version matches Mod ($modVersion)"
Check ($pluginMatch.Success -and $pluginMatch.Groups[1].Value -eq $modVersion) "PluginVersion matches csproj ($modVersion)"

foreach ($projectFile in @('src\SilksongCoop.Mod\SilksongCoop.Mod.csproj', 'src\SilksongCoop.Core\SilksongCoop.Core.csproj')) {
    [xml]$project = Get-Content (Join-Path $root $projectFile) -Raw -Encoding UTF8
    $entry = $project.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1
    $assembly = [string]$entry.AssemblyVersion
    $file = [string]$entry.FileVersion
    Check ($assembly -eq "$modVersion.0") "$projectFile AssemblyVersion is $modVersion.0 ($assembly)"
    Check ($file -eq "$modVersion.0") "$projectFile FileVersion is $modVersion.0 ($file)"
}

$protocolSource = Get-Content (Join-Path $root 'src/SilksongCoop.Core/Networking/NetworkProtocol.cs') -Raw -Encoding UTF8
$protocolMatch = [regex]::Match($protocolSource, 'const ushort Version\s*=\s*(\d+)')
Check $protocolMatch.Success 'wire protocol version is declared'
if ($protocolMatch.Success) {
    $protocolVersion = $protocolMatch.Groups[1].Value
    Check ($protocolSource -match ([regex]::Escape("SilksongCoop-Session-v$protocolVersion") + '"')) "session label matches protocol v$protocolVersion"
    Check (Test-Path -LiteralPath (Join-Path $root "docs/protocol-v$protocolVersion.md") -PathType Leaf) "protocol v$protocolVersion is documented"
}

Write-Host '==> Changelog and README' -ForegroundColor Cyan
$changelog = Get-Content (Join-Path $root 'CHANGELOG.md') -Raw -Encoding UTF8
$versionPattern = [regex]::Escape($modVersion)
$currentBeta = [regex]::Match($changelog, '(?m)^## \[(\d+\.\d+\.\d+-beta\.[1-9]\d*)\] - \d{4}-\d{2}-\d{2}\r?$')
$betaVersion = $currentBeta.Groups[1].Value
Check ($currentBeta.Success -or $changelog -match "(?m)^## \[$versionPattern\] - ") "CHANGELOG.md identifies a released beta or $modVersion"
$repository = 'https://github.com/Nirok85/silksong-coop-mod'
$stableVersion = [regex]::Match($changelog, '(?m)^## \[(\d+\.\d+\.\d+)\] - \d{4}-\d{2}-\d{2}\r?$').Groups[1].Value
$stableProtocol = $null
foreach ($file in @('README.md', 'README.ru.md', 'docs/README.md')) {
    $content = Get-Content -LiteralPath (Join-Path $root $file) -Raw -Encoding UTF8
    $rows = @($content -split '\r?\n' | Where-Object { $_ -match '^\| (Stable|Beta|Development|Стабильный|Бета|Разработка) \|' })
    $protocolLink = if ($file.StartsWith('docs/')) { "protocol-v$protocolVersion.md" } else { "docs/protocol-v$protocolVersion.md" }
    $stable = @($rows | Where-Object { $_ -match '^\| (Stable|Стабильный) \|' })
    $stableLink = "$repository/releases/tag/v$stableVersion"
    $stableProtocolLink = if ($file.StartsWith('docs/')) { 'protocol-v(\d+)\.md' } else { 'docs/protocol-v(\d+)\.md' }
    $stableWire = [regex]::Match(($stable -join ''), "\]\($stableProtocolLink\)")
    $wire = $stableWire.Groups[1].Value
    Check ($stableVersion -and $stable.Count -eq 1 -and $stable[0].Contains("| v$stableVersion ") -and
        $stable[0].Contains("($stableLink)") -and $stableWire.Success -and
        (Test-Path -LiteralPath (Join-Path $root "docs/protocol-v$wire.md") -PathType Leaf) -and
        ($null -eq $stableProtocol -or $stableProtocol -eq $wire)) "$file identifies stable $stableVersion and its wire protocol"
    if ($null -eq $stableProtocol) { $stableProtocol = $wire }
    $development = @($rows | Where-Object { $_ -match '^\| (Development|Разработка) \|' })
    Check ($development.Count -eq 1 -and $development[0].Contains("| **$modVersion** | [v$protocolVersion]($protocolLink) |")) "$file identifies development $modVersion / v$protocolVersion"

    if ($currentBeta.Success) {
        $betaLink = "$repository/releases/tag/v$betaVersion"
        $beta = @($rows | Where-Object { $_ -match '^\| (Beta|Бета) \|' })
        Check ($rows.Count -eq 3 -and $beta.Count -eq 1 -and
            $beta[0].Contains("| v$betaVersion ") -and $beta[0].Contains("[v$protocolVersion]($protocolLink)") -and
            $beta[0].Contains("($betaLink)")) "$file identifies beta $betaVersion / v$protocolVersion"
        $releaseLinks = @([regex]::Matches($content, '/releases/(?:tag|download)/v\d+\.\d+\.\d+-beta\.[1-9]\d*') |
            ForEach-Object { ($_.Value -split '/')[-1] } | Select-Object -Unique)
        Check ($releaseLinks.Count -eq 1 -and $releaseLinks[0] -ceq "v$betaVersion") "$file links only to current beta $betaVersion"
        if ($file -ne 'docs/README.md') {
            $badgeVersion = $betaVersion.Replace('-', '--')
            Check ($content.Contains("/badge/Beta-$badgeVersion-")) "$file badge identifies beta $betaVersion"
            Check ($content.Contains("SilksongCoop_v$modVersion.zip")) "$file identifies the source build archive"
        }
    }
}

if ($currentBeta.Success) {
    $expectedLink = "$repository/releases/tag/v$betaVersion"
    foreach ($file in @('docs/testing.md', 'docs/release-checklist.md')) {
        $content = Get-Content -LiteralPath (Join-Path $root $file) -Raw -Encoding UTF8
        Check ($content.Contains("($expectedLink)") -and $content.Contains("(protocol-v$protocolVersion.md)") -and
            $content.Contains("($repository/tree/v$betaVersion)")) "$file links the current beta, its protocol and the source tag"
    }
}

$roadmap = Get-Content (Join-Path $root 'ROADMAP.md') -Raw -Encoding UTF8
Check ($roadmap -match [regex]::Escape("v$modVersion")) "ROADMAP.md mentions v$modVersion"
if ($currentBeta.Success) {
    $roadmapBeta = [regex]::Match($roadmap,
        '(?:Актуальная бета|Кандидат в бета-релиз) — \[v(\d+\.\d+\.\d+-beta\.[1-9]\d*)\]\([^)]*/releases/tag/v(\d+\.\d+\.\d+-beta\.[1-9]\d*)\)')
    Check ($roadmapBeta.Success -and $roadmapBeta.Groups[1].Value -ceq $betaVersion -and
        $roadmapBeta.Groups[2].Value -ceq $betaVersion) "ROADMAP.md identifies beta $betaVersion"
}

Write-Host '==> Working tree' -ForegroundColor Cyan
$status = & git -C $root status --porcelain
if ($LASTEXITCODE -ne 0) {
    throw "Cannot verify working tree: git status exited with $LASTEXITCODE"
}
if ($AllowDirty) {
    Write-Host '  [skip] dirty tree allowed (-AllowDirty)' -ForegroundColor Yellow
}
else {
    Check ([string]::IsNullOrWhiteSpace(($status -join "`n"))) 'git working tree is clean'
}

if ($MetadataOnly) {
    if ($failures.Count -gt 0) { exit 1 }
    Write-Host "Release metadata verified for $modVersion."
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ManagedDir) -or
    -not (Test-Path -LiteralPath (Join-Path $ManagedDir 'Assembly-CSharp.dll') -PathType Leaf)) {
    throw 'Full preflight requires -ManagedDir (or ManagedDir) with Assembly-CSharp.dll. Use -MetadataOnly for metadata checks.'
}
$ManagedDir = (Resolve-Path -LiteralPath $ManagedDir).Path
if (-not $NoRestore) {
    & dotnet restore (Join-Path $root 'SilksongCoop.sln') --locked-mode
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host '==> Build (warnings as errors)'  -ForegroundColor Cyan
$buildArgs = @(
    (Join-Path $root 'SilksongCoop.sln'),
    '-c', 'Release',
    '-p:TreatWarningsAsErrors=true',
    '-v:minimal',
    '--no-restore',
    "-p:ManagedDir=$ManagedDir"
)

$buildSucceeded = $false
& dotnet build @buildArgs
if ($LASTEXITCODE -ne 0) {
    $failures.Add("dotnet build failed with exit code $LASTEXITCODE")
    Write-Host '  [FAIL] build failed' -ForegroundColor Red
}
else {
    $buildSucceeded = $true
    Write-Host '  [ok]   build succeeded' -ForegroundColor Green
}

if ($SkipTests) {
    Write-Host '  [skip] tests (-SkipTests)' -ForegroundColor Yellow
}
elseif (-not $buildSucceeded) {
    # Running --no-build after a failed build would test stale binaries from an earlier
    # build and could print "tests passed" for code that no longer compiles.
    Write-Host '  [skip] tests skipped because the build failed' -ForegroundColor Yellow
}
else {
    Write-Host '==> Tests' -ForegroundColor Cyan
    & dotnet test (Join-Path $root 'SilksongCoop.sln') -c Release --no-build --verbosity minimal
    if ($LASTEXITCODE -ne 0) {
        $failures.Add("dotnet test failed with exit code $LASTEXITCODE")
        Write-Host '  [FAIL] tests failed' -ForegroundColor Red
    }
    $coreTestsSucceeded = $LASTEXITCODE -eq 0

    Write-Host '==> Production source runtime checks' -ForegroundColor Cyan
    $runtimeChecksSucceeded = $true
    foreach ($checkProject in @(
        'SilksongCoop.RuntimeChecks',
        'SilksongCoop.ModSourceChecks',
        'SilksongCoop.WalletPumpChecks',
        'SilksongCoop.SolSessionChecks'
    )) {
        $runtimeCheckArgs = @(
            'run',
            '--project', (Join-Path $root "tests/$checkProject/$checkProject.csproj"),
            '-c', 'Release',
            '--no-build'
        )
        & dotnet @runtimeCheckArgs
        if ($LASTEXITCODE -ne 0) {
            $runtimeChecksSucceeded = $false
            $failures.Add("$checkProject failed with exit code $LASTEXITCODE")
            Write-Host "  [FAIL] $checkProject failed" -ForegroundColor Red
        }
        else {
            Write-Host "  [ok]   $checkProject passed" -ForegroundColor Green
        }
    }
    if ($coreTestsSucceeded -and $runtimeChecksSucceeded) {
        Write-Host '  [ok]   tests and production source runtime checks passed' -ForegroundColor Green
    }
}

if ($buildSucceeded) {
    Write-Host '==> Game binding metadata' -ForegroundColor Cyan
    $bindingArgs = @('run', '--project', (Join-Path $root 'tools/SilksongCoop.BindingCheck/SilksongCoop.BindingCheck.csproj'), '-c', 'Release', '--no-build', '--', $ManagedDir)
    $bindingCheckOutput = & dotnet @bindingArgs 2>&1
    $bindingExitCode = $LASTEXITCODE
    $bindingCheckOutput | ForEach-Object { Write-Host "  $_" }
    if ($bindingExitCode -ne 0) {
        $failures.Add('game binding metadata check failed')
        Write-Host '  [FAIL] game binding metadata check failed' -ForegroundColor Red
    }
    else {
        Write-Host '  [ok]   game binding metadata check passed' -ForegroundColor Green
    }
}

Write-Host '==> Built DLL version' -ForegroundColor Cyan
$modDll = Join-Path $root 'src\SilksongCoop.Mod\bin\Release\netstandard2.1\SilksongCoop.Mod.dll'
$coreDll = Join-Path $root 'src\SilksongCoop.Core\bin\Release\netstandard2.1\SilksongCoop.Core.dll'
foreach ($dll in @($modDll, $coreDll)) {
    if (-not (Test-Path $dll)) {
        $failures.Add("Missing build output: $dll")
        Write-Host "  [FAIL] missing $dll" -ForegroundColor Red
        continue
    }
    $product = (Get-Item $dll).VersionInfo.ProductVersion
    $isExpected = ($product -ceq $modVersion) -or
        ($product -clike "$modVersion+*")
    Check $isExpected "$([System.IO.Path]::GetFileName($dll)) ProductVersion matches $modVersion ($product)"
}

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host "Preflight failed with $($failures.Count) problem(s):" -ForegroundColor Red
    foreach ($failure in $failures) { Write-Host "  - $failure" -ForegroundColor Red }
    exit 1
}

Write-Host ''
Write-Host "Preflight passed for $modVersion." -ForegroundColor Green
Write-Host 'For publication, follow docs/RELEASING.md for the selected release channel.'
