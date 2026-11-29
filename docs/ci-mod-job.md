# Mod CI job

GitHub-hosted jobs build the headless solution filter, run xUnit, the four
console checks and a network smoke, and check release metadata.
The Mod preflight needs the installed game's managed assemblies. It runs on
pushes to `master`, release tags (`v*`), or manual runs only when the repository
variable `SILKSONG_MOD_RUNNER_ENABLED` is set to the exact string `true`. With
the variable absent or false, GitHub skips the job so CI does not wait
indefinitely for a missing runner.

On a release tag, enabling the runner makes the `mod-status` gate require a
successful Mod build. When the variable is absent, CI records an opt-in skip.
In that case record a manual build of the exact release commit before publishing.

Register a self-hosted Linux runner with labels `self-hosted`, `linux`, and
`silksong`, PowerShell, and access to the installed game. Set repository
variables `SILKSONG_MOD_RUNNER_ENABLED=true` and `SILKSONG_MANAGED_DIR` to the
absolute managed assembly directory outside the checkout. Restrict the
`silksong-mod-build` environment to protected `master` and trusted release tags
matching `v*`. The workflow then runs
the full release preflight, including Mod/Core builds and tests.

A skipped job means the game build was not checked. A successful build does not
exercise Unity or Steam. Use the live scenarios in the [release checklist](release-checklist.md)
before publishing.
