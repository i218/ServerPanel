#requires -Version 7.6
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Package)

# Isolated process/API smoke, not a visual GUI test. Never stops an existing panel.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (Get-CimInstance Win32_Process -Filter "Name = 'ServerPanel.App.exe'") {
    throw 'Close the existing panel before running the isolated updater smoke test.'
}
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'src/ServerPanel.App/ServerPanel.App.csproj'))).Project.PropertyGroup.Version
$assembly = Join-Path $repo 'src/ServerPanel.App/bin/Release/net10.0/ServerPanel.App.dll'
[void][Reflection.Assembly]::LoadFrom($assembly)
$attempt = [Guid]::NewGuid().ToString('N')
$cache = Join-Path ([ServerPanel.App.Services.PanelUpdateInstaller]::CacheRoot) $attempt
$smoke = Join-Path $PSScriptRoot ('.staging-smoke-' + $attempt)
[void](New-Item -ItemType Directory -Path $cache, $smoke)
$newExe = [ServerPanel.App.Services.GitHubReleaseClient]::ExtractExecutable([IO.Path]::GetFullPath($Package), [Version]$version, $cache)
$target = Join-Path $smoke 'ServerPanel.App.exe'
$helper = Join-Path $cache 'helper.exe'
Copy-Item -LiteralPath $newExe -Destination $target
Copy-Item -LiteralPath $target -Destination $helper
$database = Join-Path $smoke 'isolated.db'
$owned = [Collections.Generic.List[Diagnostics.Process]]::new()
$installer = $null

function Wait-PanelApi([Diagnostics.Process] $Process) {
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while ($wait.Elapsed.TotalSeconds -lt 20) {
        if ($Process.HasExited) { throw 'The isolated panel exited before API startup.' }
        $listeners = @(Get-NetTCPConnection -State Listen -OwningProcess $Process.Id -ErrorAction SilentlyContinue)
        foreach ($listener in $listeners) {
            $address = "http://127.0.0.1:$($listener.LocalPort)"
            try {
                $null = Invoke-RestMethod "$address/health" -TimeoutSec 1
                return $address
            } catch { }
        }
        Start-Sleep -Milliseconds 200
    }
    throw 'Timed out waiting for the isolated panel API.'
}

function Stop-OwnedPanel([Diagnostics.Process] $Process) {
    $Process.Refresh()
    if (!$Process.HasExited) {
        $identity = Get-CimInstance Win32_Process -Filter "ProcessId = $($Process.Id)"
        if ($identity.ExecutablePath -cne $target) { throw 'Owned smoke-process identity changed; refusing to terminate it.' }
        $Process.Kill()
        $Process.WaitForExit()
    }
}

try {
    $start = [Diagnostics.ProcessStartInfo]::new($target)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in @('--after-update', $database, '0', '17', 'hidden')) { $start.ArgumentList.Add($argument) }
    $parent = [Diagnostics.Process]::Start($start)
    $owned.Add($parent)
    $before = Wait-PanelApi $parent
    $null = Invoke-RestMethod "$before/api/hosts/update-smoke/heartbeat" -Method Post -ContentType 'application/json' -Body '{"name":"Update smoke"}'
    $configuration = @{ DatabasePath = $database; ApiPort = 0; RetentionDays = 17 }
    $plan = @{ Target = $target; TargetHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        NewHash = (Get-FileHash -LiteralPath $newExe -Algorithm SHA256).Hash; ParentId = $parent.Id
        ParentStartedTicks = $parent.StartTime.ToUniversalTime().Ticks; CreatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        Configuration = $configuration; Hidden = $true }
    $planPath = Join-Path $cache 'install.json'
    $plan | ConvertTo-Json | Set-Content -LiteralPath $planPath -Encoding utf8NoBOM
    $helperStart = [Diagnostics.ProcessStartInfo]::new($helper)
    $helperStart.UseShellExecute = $false
    $helperStart.CreateNoWindow = $true
    $helperStart.ArgumentList.Add('--apply-update')
    $helperStart.ArgumentList.Add($planPath)
    $installer = [Diagnostics.Process]::Start($helperStart)
    $readyWait = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath (Join-Path $cache 'ready.txt'))) {
        if ($installer.HasExited -or $readyWait.Elapsed.TotalSeconds -gt 20) { throw 'Helper did not confirm parent identity/readiness.' }
        Start-Sleep -Milliseconds 100
    }
    if ($installer.HasExited) { throw 'Helper exited instead of waiting for the parent.' }
    Stop-OwnedPanel $parent
    if (!$installer.WaitForExit(20000) -or $installer.ExitCode -ne 0) { throw 'Installer failed; inspect result.txt.' }
    $restarted = @(Get-CimInstance Win32_Process -Filter "Name = 'ServerPanel.App.exe'" | Where-Object ExecutablePath -CEQ $target)
    if ($restarted.Count -ne 1) { throw 'Expected exactly one restarted isolated panel.' }
    $child = [Diagnostics.Process]::GetProcessById($restarted[0].ProcessId)
    $owned.Add($child)
    $after = Wait-PanelApi $child
    # Invoke-RestMethod preserves a top-level JSON array as one pipeline object.
    # Decode the raw response explicitly so Where-Object receives individual hosts.
    $hostResponse = Invoke-WebRequest "$after/api/hosts"
    $hostResponse.Content | Set-Content -LiteralPath (Join-Path $smoke 'hosts-after.json') -Encoding utf8NoBOM
    $hosts = $hostResponse.Content | ConvertFrom-Json
    if (@($hosts | Where-Object { $_.id -eq 'update-smoke' }).Count -ne 1) { throw 'Persisted host did not survive replacement/restart.' }
    if (!(Get-ChildItem -LiteralPath $smoke -Filter '*.previous-*')) { throw 'Previous executable was not preserved.' }
    $result = [ordered]@{ version = $version; packageValidated = $true; helperReady = $true; replacementAndRestart = $true
        apiBefore = $before; apiAfter = $after; persistedHost = $true; parentId = $parent.Id; restartedId = $child.Id
        visualGuiVerified = $false; database = $database; helperResult = (Get-Content -Raw -LiteralPath (Join-Path $cache 'result.txt')).Trim() }
    $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $smoke 'smoke-result.json') -Encoding utf8NoBOM
    $result | ConvertTo-Json
} finally {
    if ($null -ne $installer) {
        $installer.Refresh()
        if (!$installer.HasExited) {
            $identity = Get-CimInstance Win32_Process -Filter "ProcessId = $($installer.Id)"
            if ($identity.ExecutablePath -cne $helper) { throw 'Helper identity changed; refusing to terminate it.' }
            $installer.Kill()
            $installer.WaitForExit()
        }
        $installer.Dispose()
    }
    foreach ($process in $owned) { Stop-OwnedPanel $process; $process.Dispose() }
    foreach ($leftover in @(Get-CimInstance Win32_Process -Filter "Name = 'ServerPanel.App.exe'" | Where-Object ExecutablePath -CEQ $target)) {
        $process = [Diagnostics.Process]::GetProcessById($leftover.ProcessId)
        Stop-OwnedPanel $process
        $process.Dispose()
    }
    # Evidence and recovery artifacts are intentionally retained; no recursive deletion.
}
