#requires -Version 7.0
param([Parameter(Mandatory)][string] $Executable)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$accountTempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$accountSmokeRoot = Join-Path $accountTempRoot ('ServerPanel.Accounts.Smoke-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($accountSmokeRoot) | Out-Null
$accountSmokeKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $accountSmokeIdentity = [Guid]::NewGuid().ToString()
    $accountSmokeDatabase = Join-Path $accountSmokeRoot 'panel.db'
    $accountPreviousInfo = $null
    foreach ($accountExportIndex in @(1, 2)) {
        $accountOutput = Join-Path $accountSmokeRoot "public-$accountExportIndex.json"
        $accountStart = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Executable).Path)
        $accountStart.UseShellExecute = $false
        $accountStart.CreateNoWindow = $true
        $accountStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $accountStart.RedirectStandardError = $true
        $accountStart.RedirectStandardOutput = $true
        $accountStart.WorkingDirectory = $accountSmokeRoot
        foreach ($accountEnvKey in @($accountStart.Environment.Keys)) {
            if ($accountEnvKey.StartsWith('SERVERPANEL_') -or $accountEnvKey.StartsWith('ASPNETCORE_')) { $accountStart.Environment.Remove($accountEnvKey) | Out-Null }
        }
        $accountStart.Environment['SERVERPANEL_INSTANCE_ID'] = $accountSmokeIdentity
        $accountStart.Environment['SERVERPANEL_DATABASE_PATH'] = $accountSmokeDatabase
        $accountStart.Environment['SERVERPANEL_ACCOUNTS_OWNER_KEY'] = [Convert]::ToBase64String($accountSmokeKey.ExportSubjectPublicKeyInfo())
        $accountStart.ArgumentList.Add('--accounts-info')
        $accountStart.ArgumentList.Add($accountOutput)
        $accountProcess = [Diagnostics.Process]::Start($accountStart)
        try {
            $accountErrors = $accountProcess.StandardError.ReadToEndAsync()
            $accountStdout = $accountProcess.StandardOutput.ReadToEndAsync()
            if (!$accountProcess.WaitForExit(30000)) { $accountProcess.Kill($true); throw 'Packaged account export timed out.' }
            if ($accountProcess.ExitCode -ne 0 -or !(Test-Path -LiteralPath $accountOutput)) { throw 'Packaged account export failed.' }
        } finally { $accountProcess.Dispose() }
        $accountInfo = Get-Content -LiteralPath $accountOutput -Raw | ConvertFrom-Json
        if ($accountInfo.instanceId -ne $accountSmokeIdentity -or [Guid]::Parse($accountInfo.ownerId) -eq [Guid]::Empty -or !$accountInfo.issuerPublicKey) { throw 'Invalid public account identity.' }
        if ($accountPreviousInfo -and ($accountPreviousInfo.issuerPublicKey -cne $accountInfo.issuerPublicKey -or $accountPreviousInfo.ownerId -ne $accountInfo.ownerId)) { throw 'Issuer identity changed on reopen.' }
        $accountPreviousInfo = $accountInfo
    }
    Write-Host 'Packaged panel account export/DPAPI reopen smoke passed.'
} finally {
    $accountSmokeKey.Dispose()
    $accountResolvedRoot = [IO.Path]::GetFullPath($accountSmokeRoot)
    if (!$accountResolvedRoot.StartsWith($accountTempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($accountResolvedRoot) -notmatch '^ServerPanel\.Accounts\.Smoke-[0-9a-f]{32}$') { throw 'Unsafe smoke cleanup path.' }
    Remove-Item -LiteralPath $accountResolvedRoot -Recurse -Force
}
