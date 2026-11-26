#requires -Version 7.0
param([Parameter(Mandatory)][string] $Executable)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$smokeIdentity = [Guid]::NewGuid().ToString()
$smokeSession = [Guid]::NewGuid().ToString()
$smokeAgent = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
$smokeReader = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
$smokeOperator = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
$smokeControlSession = [Guid]::NewGuid().ToString()
$smokeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('ServerPanel.Relay.Smoke-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($smokeDirectory) | Out-Null
$smokeStart = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Executable).Path)
$smokeStart.UseShellExecute = $false
$smokeStart.CreateNoWindow = $true
$smokeStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$smokeStart.RedirectStandardOutput = $true
$smokeStart.RedirectStandardError = $true
$smokeStart.WorkingDirectory = $smokeDirectory
foreach ($smokeKey in @($smokeStart.Environment.Keys)) {
    if ($smokeKey.StartsWith('SERVERPANEL_') -or $smokeKey.StartsWith('ASPNETCORE_')) { $smokeStart.Environment.Remove($smokeKey) | Out-Null }
}
$smokeStart.Environment['SERVERPANEL_RELAY_INSTANCE_ID'] = $smokeIdentity
$smokeStart.Environment['SERVERPANEL_RELAY_AGENT_TOKEN'] = $smokeAgent
$smokeStart.Environment['SERVERPANEL_RELAY_READ_TOKEN'] = $smokeReader
$smokeStart.Environment['SERVERPANEL_RELAY_LISTEN_URL'] = 'http://127.0.0.1:0'
$smokeStart.Environment['SERVERPANEL_RELAY_CONTROL_TOKEN'] = $smokeOperator
$smokeStart.Environment['SERVERPANEL_RELAY_CONTROL_DATABASE'] = Join-Path $smokeDirectory 'control.db'
$smokeProcess = [Diagnostics.Process]::Start($smokeStart)
$smokeHttp = [Net.Http.HttpClient]::new()
$smokeHttp.Timeout = [TimeSpan]::FromSeconds(5)
function Invoke-SmokeRequest([string] $Path, [string] $Key, $Body = $null) {
    $smokeMethod = if ($null -eq $Body) { [Net.Http.HttpMethod]::Get } else { [Net.Http.HttpMethod]::Post }
    $smokeRequest = [Net.Http.HttpRequestMessage]::new($smokeMethod, $Path)
    $smokeRequest.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Key)
    if ($null -ne $Body) { $smokeRequest.Content = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Depth 8 -Compress), [Text.Encoding]::UTF8, 'application/json') }
    try {
        $smokeResponse = $smokeHttp.SendAsync($smokeRequest).GetAwaiter().GetResult()
        try { return @{ Status = [int]$smokeResponse.StatusCode; Body = $smokeResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult() } }
        finally { $smokeResponse.Dispose() }
    } finally { $smokeRequest.Dispose() }
}
try {
    $smokeErrors = $smokeProcess.StandardError.ReadToEndAsync()
    $smokeDeadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    $smokeOrigin = $null
    while (!$smokeProcess.HasExited -and [DateTimeOffset]::UtcNow -lt $smokeDeadline) {
        $smokeLineTask = $smokeProcess.StandardOutput.ReadLineAsync()
        if (!$smokeLineTask.Wait([TimeSpan]::FromSeconds(30))) { break }
        $smokeLine = $smokeLineTask.Result
        if ($smokeLine -match 'Now listening on: (http://127\.0\.0\.1:\d+)') { $smokeOrigin = $Matches[1]; break }
    }
    if (!$smokeOrigin) { throw 'Standalone relay did not start on its temporary listener.' }
    $smokeDrain = $smokeProcess.StandardOutput.ReadToEndAsync()
    $smokeHttp.BaseAddress = [Uri]$smokeOrigin
    if ((Invoke-SmokeRequest '/api/v1/panel/info' $smokeReader).Status -ne 503) { throw 'Relay must start offline.' }
    $smokeRegistration = @{ instanceId = $smokeIdentity; sessionId = $smokeSession }
    if ((Invoke-SmokeRequest '/api/v1/relay/session' $smokeReader $smokeRegistration).Status -ne 401) { throw 'Reader key accepted for agent registration.' }
    if ((Invoke-SmokeRequest '/api/v1/relay/session' $smokeAgent $smokeRegistration).Status -ne 204) { throw 'Agent registration failed.' }
    $smokeUpdate = @{ instanceId = $smokeIdentity; sessionId = $smokeSession; sequence = 1;
        info = @{ protocolVersion = 1; instanceId = $smokeIdentity; version = 'smoke'; capabilities = @('snapshot', 'service-control'); controlSessionId = $smokeControlSession };
        snapshot = @{ instanceId = $smokeIdentity; capturedAtUtc = [DateTimeOffset]::UtcNow.ToString('O'); hosts = @();
            services = @(@{ id = 'test'; name = 'Test'; category = 'Other'; isRunning = $false; runtimeId = 'stopped' }); controlSessionId = $smokeControlSession } }
    if ((Invoke-SmokeRequest '/api/v1/relay/snapshots' $smokeAgent $smokeUpdate).Status -ne 204) { throw 'Snapshot publication failed.' }
    $smokeRead = Invoke-SmokeRequest '/api/v1/panel/snapshot' $smokeReader
    if ($smokeRead.Status -ne 200 -or ($smokeRead.Body | ConvertFrom-Json).instanceId -ne $smokeIdentity) { throw 'Reader snapshot mismatch.' }
    if ((Invoke-SmokeRequest '/api/v1/panel/snapshot' $smokeAgent).Status -ne 401) { throw 'Agent key accepted for reader access.' }
    if ((Invoke-SmokeRequest '/api/hosts' $smokeReader).Status -ne 404) { throw 'Legacy API exposed.' }
    $smokeCommand = @{ requestId = [Guid]::NewGuid().ToString(); instanceId = $smokeIdentity; panelSessionId = $smokeControlSession;
        serviceId = 'test'; action = 'start'; expectedRuntimeId = 'stopped'; expiresAtUtc = [DateTimeOffset]::UtcNow.AddSeconds(55).ToString('O'); targetKind = 'service' }
    if ((Invoke-SmokeRequest '/api/v1/panel/commands' $smokeReader $smokeCommand).Status -ne 401) { throw 'Reader key accepted a command.' }
    foreach ($smokeRepeat in 1..2) {
        if ((Invoke-SmokeRequest '/api/v1/panel/commands' $smokeOperator $smokeCommand).Status -ne 202) { throw 'Operator admission failed.' }
    }
    $smokeExchange = @{ instanceId = $smokeIdentity; sessionId = $smokeSession; results = @() }
    $smokeBatch = (Invoke-SmokeRequest '/api/v1/relay/control' $smokeAgent $smokeExchange).Body | ConvertFrom-Json
    if ($smokeBatch.requests.Count -ne 1 -or $smokeBatch.requests[0].requestId -ne $smokeCommand.requestId) { throw 'Command deduplication failed.' }
    $smokeExchange.results = @(@{ request = $smokeCommand; status = 'Succeeded'; code = 'smoke'; updatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O') })
    if ((Invoke-SmokeRequest '/api/v1/relay/control' $smokeAgent $smokeExchange).Status -ne 200) { throw 'Control acknowledgement failed.' }
    $smokeStatus = (Invoke-SmokeRequest ('/api/v1/panel/commands/' + $smokeCommand.requestId) $smokeOperator).Body | ConvertFrom-Json
    if ($smokeStatus.status -ne 'Succeeded') { throw 'Durable command result missing.' }
    Write-Host 'Relay package smoke passed (temporary loopback listener).'
} finally {
    $smokeHttp.Dispose()
    if (!$smokeProcess.HasExited) { $smokeProcess.Kill($true); $smokeProcess.WaitForExit(5000) | Out-Null }
    $smokeProcess.Dispose()
    foreach ($smokeFile in @('control.db', 'control.db-journal', 'control.db-shm', 'control.db-wal')) {
        $smokeFilePath = Join-Path $smokeDirectory $smokeFile
        if (Test-Path -LiteralPath $smokeFilePath) { Remove-Item -LiteralPath $smokeFilePath }
    }
    Remove-Item -LiteralPath $smokeDirectory
}
