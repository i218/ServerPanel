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

The `Publish release` workflow checks out that exact tag, checks that it matches the project version, builds/tests on Windows, and publishes the ZIP and checksum to the repository's Releases tab. The workflow can also be started manually from Actions with an **existing** tag. Publishing the same release again fails safely; it does not replace existing assets.

Only the publish job receives `contents: write`; build/test has read access. The workflow uses the temporary built-in `GITHUB_TOKEN`, so no personal access token secret is required. Actions must be enabled by the repository/organization. This does not change repository visibility: releases in a private repository remain private.
