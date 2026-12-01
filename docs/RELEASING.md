# Release process

How a new version of the mod is built, tagged and published to GitHub.
The process is repeatable from a clean clone plus a Silksong install and the
pinned external inputs. It is **not** a byte-for-byte reproducible build: BepInEx
is downloaded, the game DLLs come from the local install, and archive metadata may
vary between machines. The published SHA-256 manifest is the integrity reference
for the exact artifacts that were released.

## 0. Prerequisites

| Requirement | Check |
|---|---|
| Git + write access to `Nirok85/silksong-coop-mod` | `git push --dry-run origin master` |
| `gh` authenticated | `gh auth status` |
| .NET SDK 8 (also used for `netstandard2.1`) | `dotnet --version` |
| PowerShell 7.2 or newer, including for the Bash wrapper | `pwsh --version` |
| Python 3.11 or newer for local stable verification | `python3 --version` |
| Silksong installed (for the game's managed DLLs) | see `ManagedDir` below |

`git` authenticates through `gh`:

```bash
git config --global credential.https://github.com.helper '!gh auth git-credential'
```

Use a token with **Contents: Read and write** for authorized source or tag pushes. It must additionally have
**Workflows: Read and write** if the release touches `.github/workflows/` —
otherwise the push is rejected with
`refusing to allow a Personal Access Token to create or update workflow ...`.
Fine-grained tokens get permissions at <https://github.com/settings/personal-access-tokens>.

If `dotnet` is installed per-user and the shell cannot find it:

```bash
export PATH="$HOME/.dotnet:$PATH"
```

`ManagedDir` is the game's managed assemblies directory:

```bash
export ManagedDir="$HOME/.steam/steam/steamapps/common/Hollow Knight Silksong/Hollow Knight Silksong_Data/Managed"
```

## 1. Bump the version

The version lives in project metadata, the plugin constant, changelog, README files and roadmap — a release that updates only some of them
produces archives whose filenames disagree with the plugin version reported in
`BepInEx/LogOutput.log`:

| File | What |
|---|---|
| `src/SilksongCoop.Mod/SilksongCoop.Mod.csproj` | `<Version>`, `<AssemblyVersion>`, `<FileVersion>` |
| `src/SilksongCoop.Core/SilksongCoop.Core.csproj` | `<Version>`, `<AssemblyVersion>`, `<FileVersion>` |
| `src/SilksongCoop.Mod/SilksongCoopPlugin.cs` | `public const string PluginVersion` |
| `CHANGELOG.md` | new `## [X.Y.Z] - YYYY-MM-DD` or `## [X.Y.Z-beta.N] - YYYY-MM-DD` section |
| `README.md`, `README.ru.md` | stable, beta and development rows, with the current public beta badge and download link |
| `ROADMAP.md`, `docs/README.md`, `docs/game-compatibility.md` | published release and development version |

`scripts/package-release.ps1` substitutes `__VERSION__` in
`assets/INSTALL.txt` and sets the packaged Thunderstore manifest version.
The Bash wrapper calls the same script.

Sanity check before committing:

```bash
OLD=2.2.1   # the previous version
grep -rn "$OLD" --include='*.cs' --include='*.csproj' --include='*.md' . \
  | grep -v '/bin/\|/obj/'
```

Or run the cross-platform preflight, which verifies both csproj versions,
`PluginVersion`, `CHANGELOG.md`, both READMEs, `ROADMAP.md`, the working tree,
the build and the tests:

```powershell
pwsh ./scripts/preflight-release.ps1 -ManagedDir '<managed-dir>' -AllowDirty
```

`CHANGELOG.md` follows [Keep a Changelog](https://keepachangelog.com/): the
section is the release body, so write it for players, not only for maintainers.

## 2. Verify

```powershell
pwsh ./scripts/preflight-release.ps1 -ManagedDir '<managed-dir>'
```

Run full preflight from the clean release commit. It builds Release with
warnings treated as errors, runs xUnit and the four console checks, validates
game bindings against the installed assemblies and checks DLL versions.
Hosted CI runs the headless tests and network smoke. The protected Mod job compiles against installed game DLLs and runs full preflight. The **Mod build status** job marks a release tag as failed if the game-backed job is skipped or fails. A queued or cancelled run cannot authorize publication. Configure the [Silksong runner](ci-mod-job.md) before tagging a release.

Enable `require_mod` when dispatching CI on protected `master` to demand the Mod build on that run. Live tests use the exact archives from tag CI.

If the protocol changed, say so explicitly in the release notes — mixed
versions refuse to connect, so both players must update.

## 3. Build the archives

```bash
bash scripts/package-release.sh dist
```

The Bash wrapper invokes the same PowerShell packager. It is also available directly:

```powershell
pwsh ./scripts/package-release.ps1 -ManagedDir '<managed-dir>'
```

`-OutputDir` is optional; when the script is launched with `pwsh -File` and
the parameter is omitted, it defaults to `<repo>/dist`.

Produces, with the version read from `SilksongCoop.Mod.csproj`:

| File | Contents |
|---|---|
| `dist/SilksongCoop_vX.Y.Z.zip` | Windows, self-contained (BepInEx 5.4.21 x64 bundled) + docs/licenses |
| `dist/SilksongCoop_vX.Y.Z_plugin-only.zip` | the two DLLs and matching portable PDBs, config example, licenses and docs in `BepInEx/plugins/SilksongCoop/` |
| `dist/SilksongCoop_vX.Y.Z_Thunderstore.zip` | Thunderstore / r2modman / Gale mod manager package (`manifest.json`, `icon.png`, docs in root; DLLs, PDBs, config example in `plugins/SilksongCoop/`) |
| `dist/SilksongCoop_vX.Y.Z_SHA256SUMS.txt` | hashes of all three archives |

### Thunderstore Package Details

The Thunderstore archive (`SilksongCoop_vX.Y.Z_Thunderstore.zip`) is built specifically for mod managers (Thunderstore, r2modman, Gale):
- **Root files**: `manifest.json`, `icon.png`, `README.md`, `CHANGELOG.md`, `LICENSE`.
- **Mod files**: `plugins/SilksongCoop/SilksongCoop.Mod.dll`, `plugins/SilksongCoop/SilksongCoop.Core.dll`, matching `.pdb` symbols, and `com.silksong.coop.cfg.example`.
- **Prohibited files**: No loader binaries (`winhttp.dll`, `doorstop_config.ini`), no `BepInEx/` directory, and no active `com.silksong.coop.cfg`.
- **Manifest schema**: Follows the Thunderstore JSON schema (`name`: `"SilksongCoop"`, `version_number`: dynamically matched from `SilksongCoop.Mod.csproj`, `website_url`, `description` <= 250 characters, `dependencies`: `["silksong_modding-BepInExPack_Silksong-1.0.3"]`).
- **Icon**: Square 256×256 pixels PNG (up to 256 KiB).
- **Dependency**: [BepInExPack for Silksong](https://thunderstore.io/c/hollow-knight-silksong/p/silksong_modding/BepInExPack_Silksong/). The local ZIP check validates the manifest and files. Check import and dependency installation separately in clean r2modman and Gale profiles.

The script uses the cached BepInEx ZIP when present and downloads it otherwise.
Use `-BepInExZip` or `BEPINEX_ZIP` to supply a different local copy.
`SKIP_BUNDLE=1` (or `-SkipBundle`) builds the plugin-only and Thunderstore ZIPs. Use a separate output directory for this mode. A caller-provided archive
**must** be pinned with `-BepInExSha256`/`BEPINEX_SHA256`; the script refuses to
build otherwise (`-AllowUnpinnedBepInEx` / `ALLOW_UNPINNED_BEPINEX=1` exists only
for local tests, never for a release). A downloaded archive is checked against the
built-in SHA-256 pin. The plugin-only build now writes its own
`SilksongCoop_vX.Y.Z_SHA256SUMS.txt` too. Check that ZIP entry names use `/` so the
plugin-only archive extracts correctly on Unix. Do not publish without the hashes.

Verify the produced files before tagging:

```powershell
pwsh ./scripts/verify-artifacts.ps1 -Version X.Y.Z
# For two-archive mode, pass -SkipBundle. Use -Directory for a custom output path.
```

The packager validates its staged ZIPs before copying them to the output
directory. The standalone verifier checks SHA-256, exact file layouts,
AssemblyVersion, FileVersion and the compiled PluginVersion. Stable and beta tag CI pass
`-ExpectedCommit` to match both DLLs to the tag SHA. It matches each
portable PDB to its DLL by debug identity and validates mapped source paths.
A synthetic configuration must keep its hash after unpacking each archive.
Use the matching PDB in a managed debugger to resolve source lines when the
runtime log omits them.

## 4. Commit, tag, push

Stage the reviewed release files before committing and tagging.

```bash
git diff --cached --check
git commit -m "release: vX.Y.Z"
git tag -a vX.Y.Z -m "Silksong Co-op Mod vX.Y.Z — <one-line summary>"
git push origin master
git push origin vX.Y.Z
```

Wait for the required `Build and Test` workflow on the release tag. The protected Mod job uploads the three ZIPs, SHA-256 manifest, `binding-report.txt` and `build-evidence.json` as `silksong-stable` for `vX.Y.Z` or `silksong-beta` for `vX.Y.Z-beta.N`. Protect both tag patterns and allow both in the `silksong-mod-build` environment.

Archive names use the full tag. For `vX.Y.Z-beta.N`, the ZIPs are `SilksongCoop_vX.Y.Z-beta.N.zip`, `SilksongCoop_vX.Y.Z-beta.N_plugin-only.zip` and `SilksongCoop_vX.Y.Z-beta.N_Thunderstore.zip`. The checksum manifest is `SilksongCoop_vX.Y.Z-beta.N_SHA256SUMS.txt`. Assembly, plugin and Thunderstore manifest versions use the numeric `X.Y.Z`. Pass `-Tag vX.Y.Z-beta.N` to `package-release.ps1` for a local build with the same names.

## 5. Verify the live scenarios and publish

Download the CI artifact by its run ID. Use these archives for the [manual release matrix](release-checklist.md#required-stable-release-matrix). Copy the tag, commit, Steam Build ID, run ID and attempt, and checksum-manifest SHA-256 from `build-evidence.json` into the [live evidence template](live-verification.example.json). Record the UTC timestamp, operating systems and observations for each check after CI packages the archives.

```bash
gh run download RUN_ID --name silksong-stable --dir dist/stable-candidate
```

The **Publish stable** workflow runs on protected `master` in the `silksong-stable-release` environment. Configure the repository environment for `master` only with independent reviewers and prevent self-review. Protect `master` and stable tags and restrict Contents write access, including tokens and installed apps. Enable GitHub release immutability for future stable artifacts. Users who retain direct Contents write permissions can create releases through GitHub UI or API. Repository code cannot enforce its evidence rules on those actions.

Dispatch with the exact stable tag, successful tag CI run ID and completed evidence JSON. The workflow takes release notes from the tagged CHANGELOG entry and verifies the CI attempt, protected game-backed job, exact archive contents, DLL commit, and live matrix before publishing.

```bash
gh workflow run publish-stable.yml --ref master \
  -f tag=vX.Y.Z -f build_run=RUN_ID -F live_evidence=@dist/live-verification.json
```

For verification without publication, use Python 3.11 or newer, PowerShell and an authenticated GitHub CLI with read access. Generate release notes from the tagged changelog and supply them to the verifier.

```bash
pwsh ./scripts/release-notes.ps1 -Version X.Y.Z -OutputPath dist/X.Y.Z/release-notes.md
python3 scripts/publish-stable.py vX.Y.Z --run RUN_ID --smoke dist/live-verification.json \
  --notes dist/X.Y.Z/release-notes.md
```

For a beta, download the archives and evidence from the successful CI run for the exact tag. Use the same live matrix and record each UTC test time after CI packaging.

```bash
gh run download RUN_ID --name silksong-beta --dir dist/beta-candidate
python3 scripts/verify-live-evidence.py --allow-prerelease \
  --live-json dist/live-verification.json \
  --build-evidence dist/beta-candidate/build-evidence.json \
  --binding-report dist/beta-candidate/binding-report.txt \
  --dist-dir dist/beta-candidate
```

Generate notes from the exact beta changelog heading with `-Version X.Y.Z-beta.N`. Publish the verified CI archives with `gh release create --verify-tag --prerelease --latest=false` and include the checksum manifest and evidence. Record the commit and protocol in the release notes.

## 6. Post-release checks

```bash
gh release view vX.Y.Z                       # assets present, marked Latest
gh run list --limit 3                        # master build green
gh release download vX.Y.Z -D /tmp/relcheck  # archives actually downloadable
```

Verify the downloaded archives against the published SHA256 manifest and that
`dist/` is not committed (`dist/` is ignored by git). Re-download after publishing:
a local file can differ from the uploaded asset.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `fatal: could not read Username for 'https://github.com'` | no git credentials: run `gh auth login`, set the credential helper above |
| `refusing to allow a Personal Access Token to create or update workflow` | token lacks the **Workflows** permission (see step 0) |
| `zip I/O error: No such file or directory` | fixed in `72adf85`; on older revisions pass an absolute output directory |
| `dotnet: command not found` | per-user SDK: `export PATH="$HOME/.dotnet:$PATH"` |
| `release create` returns 403 / `Resource not accessible by personal access token` | token lacks **Contents: Read and write** |
| Release published without assets | assets are uploaded separately — pass them on the `gh release create` command line |
| CI red on `master` after tagging | Fix and test the commit before publishing. If the tag already has a published release, use a new version for the fix. |
