using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace ServerPanel.Connection;

public enum RelayConnectionState { Connecting, Online, Unavailable, Conflict, Rejected, Stopped }

/// <summary>An optional outbound-only snapshot publisher. It never calls a local HTTP endpoint.</summary>
public sealed class PanelRelayConnector : IAsyncDisposable
{
    private readonly Uri _address;
    private readonly string _token;
    private readonly Guid _instanceId;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Func<CancellationToken, Task<(PanelInfo Info, PanelSnapshot Snapshot)>> _capture;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeSpan _interval;
    private readonly Func<ControlRequest, ControlResult>? _acceptControl;
    private readonly Func<Guid, ControlResult?>? _getControl;
    private readonly Dictionary<Guid, ControlRequest> _pendingControl = new();
    private readonly Func<AccountOperation, AccountReply>? _accountHandler;
    private readonly Dictionary<Guid, AccountReply> _accountReports = new();
    private readonly object _gate = new();
    private Task? _worker;
    private Task? _dispose;
    private int _state = (int)RelayConnectionState.Stopped;
    public RelayConnectionState State => (RelayConnectionState)Volatile.Read(ref _state);

    public PanelRelayConnector(PanelEndpoint endpoint, Guid instanceId, string agentToken,
        Func<CancellationToken, Task<(PanelInfo Info, PanelSnapshot Snapshot)>> capture,
        HttpMessageHandler? handler = null, TimeSpan? interval = null,
        Func<ControlRequest, ControlResult>? acceptControl = null, Func<Guid, ControlResult?>? getControl = null,
        Func<AccountOperation, AccountReply>? accountHandler = null)
    {
        PanelConnectionClient.ValidateEndpoint(endpoint);
        if (instanceId == Guid.Empty) throw new ArgumentException("An installation UUID is required.");
        _ = new BearerKey(agentToken);
        _address = endpoint.Address;
        _instanceId = instanceId;
        _token = agentToken;
        _capture = capture;
        _acceptControl = acceptControl;
        _getControl = getControl;
        _accountHandler = accountHandler;
        _interval = interval ?? TimeSpan.FromSeconds(5);
        if (_interval <= TimeSpan.Zero || _interval > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(interval));
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 256 * 1024 };
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_dispose is not null, this);
            _worker ??= Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        var registered = false;
        long sequence = 0;
        var failures = 0;
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                Volatile.Write(ref _state, (int)RelayConnectionState.Connecting);
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(8));
                    if (!registered)
                    {
                        await PostAsync("session", new RelaySession(_instanceId, _sessionId), attempt.Token).ConfigureAwait(false);
                        registered = true;
                    }
                    var captured = await _capture(attempt.Token).WaitAsync(attempt.Token).ConfigureAwait(false);
                    if (captured.Info.InstanceId != _instanceId || captured.Snapshot.InstanceId != _instanceId)
                        throw new InvalidOperationException("Local snapshot identity mismatch.");
                    await PostAsync("snapshots", new RelayUpdate(_instanceId, _sessionId, ++sequence,
                        captured.Info, captured.Snapshot), attempt.Token).ConfigureAwait(false);
                    if (_acceptControl is not null) await ExchangeControlAsync(attempt.Token).ConfigureAwait(false);
                    if (_accountHandler is not null) await ExchangeAccountsAsync(attempt.Token).ConfigureAwait(false);
                    Volatile.Write(ref _state, (int)RelayConnectionState.Online);
                    failures = 0;
                    await Task.Delay(_interval, _shutdown.Token).ConfigureAwait(false);
                }
                catch (RelayRegistrationLostException)
                {
                    registered = false;
                    await BackoffAsync(++failures).ConfigureAwait(false);
                }
                catch (RelaySessionBusyException)
                {
                    registered = false;
                    await BackoffAsync(++failures, RelayConnectionState.Conflict).ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (exception.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                                                           (int?)exception.StatusCode >= 500)
                {
                    registered = false;
                    await BackoffAsync(++failures).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
                {
                    registered = false;
                    await BackoffAsync(++failures).ConfigureAwait(false);
                }
                catch (Exception) when (!_shutdown.IsCancellationRequested)
                {
                    // Configuration/authentication/session conflicts require operator intervention.
                    Volatile.Write(ref _state, (int)RelayConnectionState.Rejected);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        finally
        {
            if (registered)
            {
                // A normal panel restart need not wait for the old session lease to expire.
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await PostAsync("disconnect", new RelaySession(_instanceId, _sessionId), release.Token).ConfigureAwait(false); }
                catch { /* Offline relays expire this session; never extend application shutdown. */ }
            }
            if (_shutdown.IsCancellationRequested) Volatile.Write(ref _state, (int)RelayConnectionState.Stopped);
        }
    }

    private async Task BackoffAsync(int failures, RelayConnectionState state = RelayConnectionState.Unavailable)
    {
        Volatile.Write(ref _state, (int)state);
        var seconds = Math.Min(15, Math.Pow(2, Math.Min(failures - 1, 4)));
        await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble() * .25), _shutdown.Token).ConfigureAwait(false);
    }

    private async Task PostAsync<T>(string resource, T payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, $"api/v1/relay/{resource}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = JsonContent.Create(payload);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (resource is "snapshots" or "control" && response.StatusCode == HttpStatusCode.Gone) throw new RelayRegistrationLostException();
        if (resource == "session" && response.StatusCode == HttpStatusCode.Conflict) throw new RelaySessionBusyException();
        if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Relay redirects are not accepted.");
        response.EnsureSuccessStatusCode();
    }

    private async Task ExchangeControlAsync(CancellationToken cancellationToken)
    {
        var reports = _pendingControl.Keys.Select(id => _getControl!(id)).Where(result => result is not null).Cast<ControlResult>().ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, "api/v1/relay/control"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = JsonContent.Create(new RelayControlExchange(_instanceId, _sessionId, reports));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Gone) throw new RelayRegistrationLostException();
        if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Relay redirects are not accepted.");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<RelayControlReply>(cancellationToken)
            ?? throw new InvalidOperationException("Empty relay control reply.");
        if (reply.Requests is null || reply.Requests.Length > 16 ||
            reply.Requests.Any(command => !ControlProtocol.Valid(command) || command.InstanceId != _instanceId))
            throw new InvalidOperationException("Invalid relay command batch.");
        foreach (var report in reports.Where(result => ControlProtocol.Terminal(result.Status))) _pendingControl.Remove(report.Request.RequestId);
        foreach (var command in reply.Requests)
        {
            if (!_pendingControl.ContainsKey(command.RequestId) && _pendingControl.Count >= 64) continue;
            _acceptControl!(command);
            _pendingControl[command.RequestId] = command;
        }
    }

    public void Stop() => _shutdown.Cancel();
    private async Task ExchangeAccountsAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, "api/v1/relay/accounts"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = JsonContent.Create(new RelayAccountExchange(_instanceId, _sessionId, _accountReports.Values.Take(4).ToArray()));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Gone) throw new RelayRegistrationLostException();
        if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Relay redirects are not accepted.");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<RelayAccountReply>(cancellationToken)
            ?? throw new InvalidOperationException("Invalid account exchange.");
        if (reply.Operations is null || reply.Operations.Length > 4) throw new InvalidOperationException("Oversized account exchange.");
        _accountReports.Clear();
        foreach (var operation in reply.Operations)
        {
            if (operation is null || operation.InstanceId != _instanceId) throw new InvalidOperationException("Wrong account installation.");
            _accountReports[operation.Id] = _accountHandler!(operation);
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_dispose ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (_worker is not null) await _worker.ConfigureAwait(false);
        Volatile.Write(ref _state, (int)RelayConnectionState.Stopped);
        _http.Dispose();
        // Keep the cancelled source usable for an idempotent Stop from UI quiescing.
    }
    private sealed class RelayRegistrationLostException : Exception;
    private sealed class RelaySessionBusyException : Exception;
}
