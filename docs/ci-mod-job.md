# Mod CI job

GitHub-hosted jobs build the headless solution filter, run xUnit, the four
console checks and a network smoke, and check release metadata.
The Mod preflight needs the installed game's managed assemblies. It runs on
pushes to protected `master` or protected release tags (`v*`), and on manual runs for those refs. The repository
variable `SILKSONG_MOD_RUNNER_ENABLED` must be set to the exact string `true`. With
the variable absent or false, GitHub skips the job so CI does not wait
indefinitely for a missing runner.

For stable tags `vX.Y.Z`, `mod-status` always requires a successful game-backed
Mod job. A skipped, queued, failed or cancelled run cannot authorize a stable
release. Pull requests and beta tags show when the Mod job is skipped.
Use `require_mod` to make the step mandatory on a manual run.

Register a self-hosted Linux runner with labels `self-hosted`, `linux`, and
`silksong`, PowerShell, and access to the installed game. Set repository
variables `SILKSONG_MOD_RUNNER_ENABLED=true` and `SILKSONG_MANAGED_DIR` to the
absolute managed assembly directory outside the checkout. Restrict the
`silksong-mod-build` environment to protected `master` and trusted release tags
matching `v*`. The workflow then runs
the full release preflight, including Mod/Core builds, game binding checks and
tests. Set `SILKSONG_GAME_BUILD` to the installed Steam Build ID for stable
and beta tags. CI compares the variable with the Steam app manifest in the library
containing `ManagedDir` and hashes the installed game assembly. CI verifies
all three archives and uploads `silksong-stable` or `silksong-beta` with the
binding report, game assembly hash, release commit, platform, run attempt and archive
manifest hash. Protect both tag patterns with a repository ruleset.

A skipped job means the game build was not checked. A successful build does not
exercise Unity or Steam. Use the live scenarios in the [release checklist](release-checklist.md)
before publishing.
