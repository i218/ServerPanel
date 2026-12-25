#requires -Version 7.0
[CmdletBinding()]
param([string] $Tag, [string] $OutputRoot = $PSScriptRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$relayRoot = Split-Path -Parent $PSScriptRoot
$relayProject = Join-Path $relayRoot 'src/ServerPanel.Relay/ServerPanel.Relay.csproj'
$relayVersion = ([xml](Get-Content -LiteralPath $relayProject -Raw)).Project.PropertyGroup.Version
$panelVersion = ([xml](Get-Content -LiteralPath (Join-Path $relayRoot 'src/ServerPanel.App/ServerPanel.App.csproj') -Raw)).Project.PropertyGroup.Version
if ($relayVersion -notmatch '^\d+\.\d+\.\d+$' -or $relayVersion -cne $panelVersion -or ($Tag -and $Tag -cne "v$relayVersion")) { throw 'Relay/panel versions and tag must match.' }
$relayOutput = [IO.Path]::GetFullPath($OutputRoot)
foreach ($relayRuntime in @('win-x64', 'linux-x64')) {
    $relayName = "ServerPanel-Relay-$relayVersion-$relayRuntime"
    foreach ($relayTarget in @($relayName, "$relayName.zip", "$relayName.zip.sha256")) {
        if (Test-Path -LiteralPath (Join-Path $relayOutput $relayTarget)) { throw "Output already exists: $relayTarget" }
    }
}
$relayCommit = & git -C $relayRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine relay source commit.' }
$relayDirty = @(& git -C $relayRoot status --porcelain --untracked-files=normal).Count -gt 0
foreach ($relayRuntime in @('win-x64', 'linux-x64')) {
    $relayName = "ServerPanel-Relay-$relayVersion-$relayRuntime"
    $relayStaging = Join-Path $relayOutput ('.staging-' + [Guid]::NewGuid().ToString('N'))
    $relayPayload = Join-Path $relayStaging $relayName
    New-Item -ItemType Directory -Path $relayPayload -Force | Out-Null
    & dotnet publish $relayProject -c Release -r $relayRuntime --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $relayPayload
    if ($LASTEXITCODE -ne 0) { throw 'Relay publish failed.' }
    $relayExecutable = if ($relayRuntime -eq 'win-x64') { 'ServerPanel.Relay.exe' } else { 'ServerPanel.Relay' }
    if (!(Test-Path -LiteralPath (Join-Path $relayPayload $relayExecutable))) { throw 'Relay executable is missing.' }
    if ($relayRuntime -eq 'win-x64') {
        & (Join-Path $relayRoot 'tools/smoke-relay.ps1') -Executable (Join-Path $relayPayload $relayExecutable)
    }
    foreach ($relayDoc in @('relay.md', 'relay.ru.md', 'remote-panel.md', 'remote-panel.ru.md', 'remote-control.md', 'remote-control.ru.md', 'connection-profile.example.json', 'accounts.md', 'accounts.ru.md', 'accounts-profile.example.json')) {
        Copy-Item -LiteralPath (Join-Path $relayRoot "docs/$relayDoc") -Destination $relayPayload
    }
    Copy-Item -LiteralPath (Join-Path $relayRoot 'LICENSE') -Destination $relayPayload
    @{ version = $relayVersion; tag = $Tag; commit = $relayCommit; dirty = $relayDirty; runtime = $relayRuntime;
        builtAtUtc = [DateTimeOffset]::UtcNow.ToString('O') } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $relayPayload 'release.json') -Encoding utf8NoBOM
    $relayZip = Join-Path $relayStaging "$relayName.zip"
    Compress-Archive -LiteralPath $relayPayload -DestinationPath $relayZip
    $relayHash = (Get-FileHash -LiteralPath $relayZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $relayChecksum = Join-Path $relayStaging "$relayName.zip.sha256"
    "$relayHash  $relayName.zip`n" | Set-Content -LiteralPath $relayChecksum -Encoding ascii -NoNewline
    Move-Item -LiteralPath $relayPayload -Destination (Join-Path $relayOutput $relayName)
    Move-Item -LiteralPath $relayZip -Destination (Join-Path $relayOutput "$relayName.zip")
    Move-Item -LiteralPath $relayChecksum -Destination (Join-Path $relayOutput "$relayName.zip.sha256")
    Remove-Item -LiteralPath $relayStaging
    Write-Host "Relay: $(Join-Path $relayOutput $relayName)"
}
