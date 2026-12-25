#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Tag,
    [string] $OutputRoot = $PSScriptRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$releaseRoot = Split-Path -Parent $PSScriptRoot
$releaseProject = Join-Path $releaseRoot 'src/ServerPanel.App/ServerPanel.App.csproj'
$releaseSolution = Join-Path $releaseRoot 'ServerPanel.slnx'
$releaseVersion = ([xml](Get-Content -Raw -LiteralPath $releaseProject)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
if ($releaseVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Project Version must be a stable major.minor.patch version.' }
if ($Tag -and ($Tag -notmatch '^v\d+\.\d+\.\d+$' -or $Tag -cne "v$releaseVersion")) {
    throw "Tag must match project version: v$releaseVersion"
}

$releaseOutput = [IO.Path]::GetFullPath($OutputRoot)
$releaseName = "ServerPanel-$releaseVersion-win-x64"
$releaseDirectory = Join-Path $releaseOutput $releaseName
$releaseZip = Join-Path $releaseOutput "$releaseName.zip"
$releaseChecksum = Join-Path $releaseOutput "$releaseName.zip.sha256"
foreach ($releaseTarget in @($releaseDirectory, $releaseZip, $releaseChecksum)) {
    if (Test-Path -LiteralPath $releaseTarget) { throw "Output already exists; use a new -OutputRoot: $releaseTarget" }
}

function Invoke-ReleaseDotnet([string[]] $Arguments) {
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE" }
}

Invoke-ReleaseDotnet -Arguments @('restore', $releaseSolution)
Invoke-ReleaseDotnet -Arguments @('build', $releaseSolution, '-c', 'Release', '--no-restore')
Invoke-ReleaseDotnet -Arguments @('test', $releaseSolution, '-c', 'Release', '--no-build', '--no-restore')

$releaseStaging = Join-Path $releaseOutput ('.staging-' + [Guid]::NewGuid().ToString('N'))
$releasePayload = Join-Path $releaseStaging $releaseName
New-Item -ItemType Directory -Path $releasePayload -Force | Out-Null
Invoke-ReleaseDotnet -Arguments @('publish', $releaseProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false',
    '-o', $releasePayload)

# Only discard regenerable symbols inside the newly created staging directory.
& (Join-Path $releaseRoot 'tools/smoke-accounts.ps1') -Executable (Join-Path $releasePayload 'ServerPanel.App.exe')
Get-ChildItem -LiteralPath $releasePayload -Filter '*.pdb' -File | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
Copy-Item -LiteralPath (Join-Path $releaseRoot 'README.md'), (Join-Path $releaseRoot 'README.ru.md'), (Join-Path $releaseRoot 'LICENSE') -Destination $releasePayload
$releaseDocsRoot = Join-Path $releasePayload 'docs'
New-Item -ItemType Directory -Path $releaseDocsRoot | Out-Null
# Package only tracked documentation, not local databases/logs/configuration dropped under docs/.
$releaseDocs = @(& git -c core.quotepath=false -C $releaseRoot ls-files -- docs)
if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate tracked documentation.' }
foreach ($releaseDoc in $releaseDocs) {
    if ([IO.Path]::GetExtension($releaseDoc).ToLowerInvariant() -notin @('.md', '.png', '.jpg', '.jpeg', '.svg', '.pdf') -and
        $releaseDoc -notin @('docs/connection-profile.example.json', 'docs/accounts-profile.example.json')) { continue }
    $releaseDocTarget = Join-Path $releasePayload $releaseDoc
    New-Item -ItemType Directory -Path (Split-Path -Parent $releaseDocTarget) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $releaseRoot $releaseDoc) -Destination $releaseDocTarget
}
$releaseNotes = Join-Path $PSScriptRoot "notes/v$releaseVersion.md"
if (Test-Path -LiteralPath $releaseNotes) { Copy-Item -LiteralPath $releaseNotes -Destination (Join-Path $releasePayload 'RELEASE-NOTES.md') }
$releaseCommit = (& git -C $releaseRoot rev-parse HEAD)
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine source commit.' }
$releaseDirty = @(& git -C $releaseRoot status --porcelain --untracked-files=normal).Count -gt 0
@{ version = $releaseVersion; tag = $Tag; commit = $releaseCommit; dirty = $releaseDirty; runtime = 'win-x64';
    builtAtUtc = [DateTimeOffset]::UtcNow.ToString('O') } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $releasePayload 'release.json') -Encoding utf8NoBOM

foreach ($releaseRequired in @('ServerPanel.App.exe', 'README.md', 'README.ru.md', 'LICENSE', 'docs', 'release.json')) {
    if (!(Test-Path -LiteralPath (Join-Path $releasePayload $releaseRequired))) { throw "Missing package content: $releaseRequired" }
}
$releaseStagedZip = Join-Path $releaseStaging "$releaseName.zip"
Compress-Archive -LiteralPath $releasePayload -DestinationPath $releaseStagedZip
$releaseArchive = [IO.Compression.ZipFile]::OpenRead($releaseStagedZip)
try {
    foreach ($releaseRequired in @('ServerPanel.App.exe', 'README.md', 'README.ru.md', 'LICENSE', 'release.json')) {
        if (!($releaseArchive.Entries | Where-Object Name -eq $releaseRequired)) { throw "Missing archive content: $releaseRequired" }
    }
} finally { $releaseArchive.Dispose() }
$releaseHash = (Get-FileHash -LiteralPath $releaseStagedZip -Algorithm SHA256).Hash.ToLowerInvariant()
$releaseStagedChecksum = Join-Path $releaseStaging "$releaseName.zip.sha256"
"$releaseHash  $releaseName.zip`n" | Set-Content -LiteralPath $releaseStagedChecksum -Encoding ascii -NoNewline
Move-Item -LiteralPath $releasePayload -Destination $releaseDirectory
Move-Item -LiteralPath $releaseStagedZip -Destination $releaseZip
Move-Item -LiteralPath $releaseStagedChecksum -Destination $releaseChecksum
# The staging directory is now empty. Never recursively delete a caller-provided path.
Remove-Item -LiteralPath $releaseStaging
Write-Host "Release: $releaseDirectory"
Write-Host "Archive: $releaseZip"
Write-Host "SHA-256: $releaseHash"
& (Join-Path $PSScriptRoot 'build-relay.ps1') -Tag $Tag -OutputRoot $OutputRoot
& (Join-Path $PSScriptRoot 'build-securitytool.ps1') -Tag $Tag -OutputRoot $OutputRoot
