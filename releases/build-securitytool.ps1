#requires -Version 7.0
[CmdletBinding()]
param([string] $Tag, [string] $OutputRoot = $PSScriptRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $PSScriptRoot
$toolProject = Join-Path $toolRoot 'src/ServerPanel.SecurityTool/ServerPanel.SecurityTool.csproj'
$toolVersion = ([xml](Get-Content -LiteralPath $toolProject -Raw)).Project.PropertyGroup.Version
$panelVersion = ([xml](Get-Content -LiteralPath (Join-Path $toolRoot 'src/ServerPanel.App/ServerPanel.App.csproj') -Raw)).Project.PropertyGroup.Version
if ($toolVersion -cne $panelVersion -or ($Tag -and $Tag -cne "v$toolVersion")) { throw 'Tool/panel versions and tag must match.' }
$toolOutput = [IO.Path]::GetFullPath($OutputRoot)
foreach ($toolRuntime in @('win-x64', 'linux-x64')) {
    $toolName = "ServerPanel-SecurityTool-$toolVersion-$toolRuntime"
    foreach ($toolTarget in @($toolName, "$toolName.zip", "$toolName.zip.sha256")) {
        if (Test-Path -LiteralPath (Join-Path $toolOutput $toolTarget)) { throw "Output already exists: $toolTarget" }
    }
}
$toolCommit = & git -C $toolRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine tool source commit.' }
$toolDirty = @(& git -C $toolRoot status --porcelain --untracked-files=normal).Count -gt 0
foreach ($toolRuntime in @('win-x64', 'linux-x64')) {
    $toolName = "ServerPanel-SecurityTool-$toolVersion-$toolRuntime"
    $toolStaging = Join-Path $toolOutput ('.staging-' + [Guid]::NewGuid().ToString('N'))
    $toolPayload = Join-Path $toolStaging $toolName
    New-Item -ItemType Directory -Path $toolPayload -Force | Out-Null
    & dotnet publish $toolProject -c Release -r $toolRuntime --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $toolPayload
    if ($LASTEXITCODE -ne 0) { throw 'Security tool publish failed.' }
    $toolExecutable = if ($toolRuntime -eq 'win-x64') { 'ServerPanel.SecurityTool.exe' } else { 'ServerPanel.SecurityTool' }
    if (!(Test-Path -LiteralPath (Join-Path $toolPayload $toolExecutable))) { throw 'Security tool executable is missing.' }
    if ($toolRuntime -eq 'win-x64') {
        & (Join-Path $toolPayload $toolExecutable) --self-test
        if ($LASTEXITCODE -ne 0) { throw 'Packaged security tool self-test failed.' }
    }
    $toolDocs = Join-Path $toolPayload 'docs'
    New-Item -ItemType Directory -Path $toolDocs | Out-Null
    foreach ($toolDoc in @('accounts.md', 'accounts.ru.md', 'accounts-profile.example.json', 'remote-control.md', 'remote-control.ru.md')) {
        Copy-Item -LiteralPath (Join-Path $toolRoot "docs/$toolDoc") -Destination $toolDocs
    }
    Copy-Item -LiteralPath (Join-Path $toolRoot 'LICENSE') -Destination $toolPayload
    @{ version = $toolVersion; tag = $Tag; commit = $toolCommit; dirty = $toolDirty; runtime = $toolRuntime;
        builtAtUtc = [DateTimeOffset]::UtcNow.ToString('O') } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $toolPayload 'release.json') -Encoding utf8NoBOM
    $toolZip = Join-Path $toolStaging "$toolName.zip"
    Compress-Archive -LiteralPath $toolPayload -DestinationPath $toolZip
    $toolHash = (Get-FileHash -LiteralPath $toolZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $toolChecksum = Join-Path $toolStaging "$toolName.zip.sha256"
    "$toolHash  $toolName.zip`n" | Set-Content -LiteralPath $toolChecksum -Encoding ascii -NoNewline
    Move-Item -LiteralPath $toolPayload -Destination (Join-Path $toolOutput $toolName)
    Move-Item -LiteralPath $toolZip -Destination (Join-Path $toolOutput "$toolName.zip")
    Move-Item -LiteralPath $toolChecksum -Destination (Join-Path $toolOutput "$toolName.zip.sha256")
    Remove-Item -LiteralPath $toolStaging
    Write-Host "Security tool: $(Join-Path $toolOutput $toolName)"
}
