# Development and stable releases

`main` is the source of stable releases. `development` is the integration branch for changes that are ready to test together. The initial baseline for the desktop redesign is the v0.1.4 commit `e492782`, which includes PR #14.

## Incremental changes

1. Update your view of the remote branches. Create a `feature/*`, `fix/*`, or `docs/*` branch from the current `development`.
2. Open a PR with `development` as the base. Include the tested scenarios and any follow-up work. For UI changes, follow the [desktop redesign plan](../design/DESKTOP-REDESIGN.md).
3. Review, build, and test each increment before merging to `development`. Resolve interactions between merged changes on new branches from `development`.

The [Pull request validation workflow](../../.github/workflows/validate-pull-request.yml) validates proposed merges into `development` and `main` with read-only repository access. It runs **Build and test (Windows)** and produces a [Linux x64 test package](LINUX.md#github-actions). Run the Windows checks locally with:

```powershell
dotnet restore FirebirdStudio.sln
dotnet build FirebirdStudio.sln -c Release --no-restore
dotnet test FirebirdStudio.sln -c Release --no-build --no-restore
python scripts/verify-structure.py
```

After the first successful Actions run, configure branch protection or a ruleset in GitHub to require **Build and test (Windows)** and a PR review for `development` and `main`. The workflow reports the check result. GitHub repository settings enforce it at merge time.

## Promote a release

1. Smoke-test the integrated build from `development`. Prepare the next unused `VERSION` through a PR to `development`.
2. Open a release PR from `development` to `main`. Review the combined changes, version, package expectations, and release notes.
3. After the release PR passes review and testing, merge it. Run **Publish desktop release** on `main` and verify the tag, both Windows ZIPs, the Linux archive, checksums, and the updater manifest. See the [publishing guide](WINDOWS.md#automated-github-publishing).
4. Merge any release-only changes from `main` back into `development` before starting the next cycle.
