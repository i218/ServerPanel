# Release packages

[English](README.md) | [Русский](README.ru.md)

Build locally on Windows with .NET 10 SDK and PowerShell 7:

```powershell
pwsh -File releases/build.ps1
```

The script restores, builds, runs all tests, and publishes a self-contained Windows x64 executable. Outputs go here:

- `ServerPanel-<version>-win-x64/` — executable, both README files, `docs/`, optional release notes and `release.json` provenance.
- `ServerPanel-<version>-win-x64.zip` — the complete portable package.
- `ServerPanel-<version>-win-x64.zip.sha256` — SHA-256 checksum.
- `ServerPanel-SecurityTool-<version>-win-x64/` and `ServerPanel-SecurityTool-<version>-linux-x64/`, ZIPs and checksums — invitation/session/audit/command CLI. Both packaged tools run a crypto/encrypted-key self-test before publication. [Accounts](../docs/accounts.md).
- `ServerPanel-Relay-<version>-win-x64/` and `ServerPanel-Relay-<version>-linux-x64/`, with ZIPs and checksums — standalone optional relay. The Windows package is smoke-tested locally; CI also starts the Linux package before publishing. [Setup](../docs/relay.md).

Generated packages are intentionally ignored by Git. Scripts and release notes are tracked; binaries are distributed through GitHub Releases, not committed into repository history. User databases, backups, logs and credentials are never copied into a package. Do not add them manually.

Existing output is never overwritten. For another build, choose a new `-OutputRoot` directory. A failed publish may leave a `.staging-*` folder for diagnosis. `release.json` records the commit and whether the local source tree was dirty; unsigned local builds are not guaranteed to be byte-for-byte reproducible.

## Publish to GitHub

1. Update matching `<Version>` in the App, Relay and SecurityTool projects and both README versions as needed.
2. Add `releases/notes/v<version>.md` (English first; Russian may follow). Without it, GitHub generates release notes.
3. Commit and push the source, then create and push its version tag:

```powershell
git tag -a v1.13.1 -m "ServerPanel 1.13.1"
git push origin v1.13.1
```

The `Publish release` workflow checks out that exact tag, checks that it matches the project version, builds/tests on Windows, and publishes the packages and checksums to the repository's Releases tab. The workflow can also be started manually from Actions with an **existing** tag.

### Release rules

The same rules as in the Project Aces and ShimaRin repositories, implemented in `tools/github_release.py` and covered by `tests/release/`.

- **Checks on every push.** The `Checks` workflow builds and tests every branch and pull request; documentation-only changes are skipped. A release starts only after `Checks` passes on the tag.
- **From `main` only.** The tag must point at a commit already on `main`; otherwise publishing is refused.
- **Draft → verify → publish.** The release is created as a draft, all 10 files are uploaded and compared with GitHub by size and SHA-256, and only then is it published.
- **No silent replacement.** Re-running for an already published release only verifies its files; a mismatch fails the workflow and nothing is overwritten.
- **"Latest" only for the highest version.** A late or re-run build of an older version never becomes the auto-update target.
- **Retention.** After a verified publish, the five newest stable releases and milestones `X.0.0` / `X.Y0.0` (every tenth minor) are kept. Older releases are deleted with their assets; their Git tags stay. Drafts, prereleases and immutable releases are never deleted.
- **One publisher at a time.** Publishes of different tags are queued, so "latest" and retention never race.

Only the publish job receives `contents: write`; build/test has read access. The workflow uses the temporary built-in `GITHUB_TOKEN`, so no personal access token secret is required. Actions must be enabled by the repository/organization. This does not change repository visibility: releases in a private repository remain private.
