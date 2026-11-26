using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace ServerPanel.Connection;

public sealed record AccountConnectionProfile(PanelConnectionProfile Connection, string IssuerPublicKey);
public sealed record ClientAccountSession(string Token, AccountSession Claims);
public sealed class AccountOperationUncertainException(AccountSubmission submission)
    : Exception("Account result unavailable. Retain the original operation and receipt for recovery.")
{ public AccountSubmission Submission { get; } = submission; }

public sealed class AccountClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AccountConnectionProfile _profile;
    private readonly HttpClient _http;
    public AccountClient(AccountConnectionProfile profile, HttpMessageHandler? handler = null)
    {
        if (profile.Connection.Endpoints.Count is < 1 or > 8 || profile.Connection.InstanceId == Guid.Empty) throw new ArgumentException("Invalid account profile.");
        foreach (var endpoint in profile.Connection.Endpoints) PanelConnectionClient.ValidateEndpoint(endpoint);
        using (var key = AccountCrypto.OpenPublicKey(profile.IssuerPublicKey)) { }
        _profile = profile;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 512 * 1024 };
    }
    public AccountSubmission CreateOperation(string kind, object data, ECDsa key, string? sessionToken = null)
    {
        var receipt = AccountCrypto.Secret();
        var operation = new AccountOperation(Guid.NewGuid(), _profile.Connection.InstanceId, kind, JsonSerializer.Serialize(data, Json),
            DateTimeOffset.UtcNow.AddSeconds(55), AccountCrypto.PublicKey(key), AccountCrypto.Hash(receipt), sessionToken, "");
        return new(AccountCrypto.SignOperation(operation, key), receipt);
    }
    public Task<AccountReply> ExecuteAsync(string kind, object data, ECDsa key, string? sessionToken = null, CancellationToken cancellationToken = default) =>
        ResumeAsync(CreateOperation(kind, data, key, sessionToken), cancellationToken);
    public async Task<AccountReply> ResumeAsync(AccountSubmission submission, CancellationToken cancellationToken = default)
    {
        var expires = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < expires)
        {
            foreach (var endpoint in _profile.Connection.Endpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); attempt.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.Address, "api/v1/accounts/operations"))
                    { Content = JsonContent.Create(submission, options: Json) };
                    using var accepted = await _http.SendAsync(post, attempt.Token).ConfigureAwait(false);
                    RejectRedirect(accepted); accepted.EnsureSuccessStatusCode();
                    var reply = await accepted.Content.ReadFromJsonAsync<AccountReply>(Json, attempt.Token).ConfigureAwait(false);
                    if (reply?.Status == "Pending")
                    {
                        using var poll = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Address, $"api/v1/accounts/operations/{submission.Operation.Id}"));
                        poll.Headers.Authorization = new AuthenticationHeaderValue("Receipt", submission.ReceiptToken);
                        using var response = await _http.SendAsync(poll, attempt.Token).ConfigureAwait(false);
                        RejectRedirect(response);
                        if (response.StatusCode == HttpStatusCode.NotFound) continue;
                        response.EnsureSuccessStatusCode();
                        reply = await response.Content.ReadFromJsonAsync<AccountReply>(Json, attempt.Token).ConfigureAwait(false);
                    }
                    if (reply is null || reply.Id != submission.Operation.Id) throw new InvalidOperationException("Account operation identity mismatch.");
                    if (reply.Status == "Pending") continue;
                    if (reply.Confirmation is null || AccountCrypto.Read<AccountReply>(reply.Confirmation, _profile.IssuerPublicKey, "ServerPanel/account-reply/v1") != (reply with { Confirmation = null }))
                        throw new InvalidOperationException("Invalid panel account response signature.");
                    return reply;
                }
                catch (HttpRequestException exception) when (exception.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int?)exception.StatusCode >= 500) { }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
        throw new AccountOperationUncertainException(submission);
    }
    public async Task<ClientAccountSession> LoginAsync(Guid userId, string device, ECDsa key, CancellationToken cancellationToken = default)
    {
        var challenge = await ExecuteAsync("challenge", new { userId }, key, cancellationToken: cancellationToken).ConfigureAwait(false);
        using var first = RequireData(challenge);
        var login = await ExecuteAsync("login", new { challengeId = first.RootElement.GetProperty("challengeId").GetGuid(),
            nonce = first.RootElement.GetProperty("nonce").GetString(), device }, key, cancellationToken: cancellationToken).ConfigureAwait(false);
        using var data = RequireData(login);
        var token = data.RootElement.GetProperty("token").GetString()!;
        var claims = AccountCrypto.ReadSession(token, _profile.IssuerPublicKey, _profile.Connection.InstanceId);
        if (claims is null || claims.UserId != userId || claims.PublicKey != AccountCrypto.PublicKey(key)) throw new InvalidOperationException("Invalid account session.");
        return new(token, claims);
    }
    public static JsonDocument RequireData(AccountReply reply) => reply.Status == "Complete" && reply.Data is not null
        ? JsonDocument.Parse(reply.Data) : throw new InvalidOperationException("Account operation failed: " + reply.Error);
    private static void RejectRedirect(HttpResponseMessage response)
    { if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidOperationException("Account redirects are not accepted."); }
    public void Dispose() => _http.Dispose();
}
