using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ServerPanel.Connection;

public sealed class ControlDeliveryUncertainException(Guid requestId, Exception cause)
    : Exception("Command delivery/result is uncertain. Query this request ID; never generate a new ID for a retry.", cause)
{
    public Guid RequestId { get; } = requestId;
}

public sealed partial class PanelConnectionClient
{
    /// <summary>One write attempt on the last successful read route. No implicit write failover.</summary>
    public async Task<ControlResult> SubmitControlAsync(ControlRequest command, CancellationToken cancellationToken = default)
    {
        if (!ControlProtocol.Valid(command) || command.InstanceId != _profile.InstanceId) throw new ArgumentException("Invalid command identity.");
        var endpoint = _profile.Endpoints[Volatile.Read(ref _preferred)];
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(_attemptTimeout);
        var info = await ReadAsync<PanelInfo>(endpoint, "info", probe.Token).ConfigureAwait(false);
        if (info.InstanceId != command.InstanceId || info.ProtocolVersion != 1 ||
            info.ControlSessionId != command.PanelSessionId || info.Capabilities is null || !info.Capabilities.Contains("service-control"))
            throw new InvalidOperationException("Refresh the selected panel/session before creating a command.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_attemptTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.Address, "api/v1/panel/commands"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token());
        request.Content = JsonContent.Create(command);
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Command redirects are not accepted.");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<ControlResult>(deadline.Token).ConfigureAwait(false);
            if (result is null || result.Request != command) throw new JsonException("Command response identity mismatch.");
            VerifyControlReply(result);
            return result;
        }
        catch (Exception exception) when (exception is OperationCanceledException or JsonException ||
            exception is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.RequestTimeout || (int?)http.StatusCode >= 500))
        { throw new ControlDeliveryUncertainException(command.RequestId, exception); }
    }

    /// <summary>Checks all configured routes, including offline relays' durable result journals.</summary>
    public async Task<ControlResult?> GetControlStatusAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("Request ID is required.");
        ControlResult? best = null;
        Exception? unavailable = null;
        var reachable = false;
        foreach (var endpoint in _profile.Endpoints)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_attemptTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Address, $"api/v1/panel/commands/{requestId}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token());
                using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Command redirects are not accepted.");
                if (response.StatusCode == HttpStatusCode.NotFound) { reachable = true; continue; }
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<ControlResult>(deadline.Token).ConfigureAwait(false);
                if (result is null || result.Request.RequestId != requestId || result.Request.InstanceId != _profile.InstanceId)
                    throw new InvalidOperationException("Command status identity mismatch.");
                VerifyControlReply(result);
                reachable = true;
                if (best is not null && best.Request != result.Request) throw new InvalidOperationException("Routes disagree about this request payload.");
                if (best is not null && ControlProtocol.Terminal(best.Status) && ControlProtocol.Terminal(result.Status) && best.Status != result.Status)
                    throw new InvalidOperationException("Routes disagree about the terminal outcome; reconcile before another action.");
                if (best is null || ControlProtocol.Terminal(result.Status) && !ControlProtocol.Terminal(best.Status)) best = result;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is null or HttpStatusCode.RequestTimeout || (int?)exception.StatusCode >= 500)
            { unavailable = exception; }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) { unavailable = exception; }
        }
        if (!reachable) throw new HttpRequestException("All command status routes are unavailable.", unavailable);
        return best; // Absence is not proof that an unavailable route did not accept the command.
    }
    private void VerifyControlReply(ControlResult result)
    {
        if (_accountIssuer is null) return;
        if (result.Confirmation is null)
        {
            if (ControlProtocol.Terminal(result.Status)) throw new InvalidOperationException("Terminal command result lacks a panel signature.");
            return;
        }
        if (AccountCrypto.Read<ControlResult>(result.Confirmation, _accountIssuer, "ServerPanel/control-reply/v1") != (result with { Confirmation = null }))
            throw new InvalidOperationException("Invalid panel command result signature.");
    }
}
