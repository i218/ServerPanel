using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using ServerPanel.App.Models;
using ServerPanel.Security;
using ServerPanel.Connection;

namespace ServerPanel.App.Services;

public sealed class PanelApiServer : IAsyncDisposable
{
    private readonly HostRegistry _registry;
    private readonly int _port;
    private readonly PanelRemoteOptions? _remote;
    private readonly ManagedServiceManager? _services;
    private readonly PanelControlService? _control;
    private readonly AccountAuthority? _accounts;
    private WebApplication? _application;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private bool _disposed;
    public string? ListeningAddress => _application?.Urls.FirstOrDefault();

    public PanelApiServer(HostRegistry registry, int port = 5088, PanelRemoteOptions? remote = null,
        ManagedServiceManager? services = null, PanelControlService? control = null, AccountAuthority? accounts = null)
    {
        _registry = registry;
        _port = port;
        _remote = remote;
        _services = services;
        _control = control;
        _accounts = accounts;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_application is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options =>
        {
            if (_port == 0)
                options.Listen(IPAddress.Loopback, 0);
            else
                options.ListenLocalhost(_port);
        });
        builder.Services.AddCors(options => options.AddPolicy("PanelRead", policy =>
        {
            if (_remote is { Origins.Count: > 0 }) policy.WithOrigins(_remote.Origins.ToArray());
            policy.WithMethods(_remote?.ControlKey is null && _accounts is null ? ["GET"] : ["GET", "POST"])
                .WithHeaders("Authorization", "Content-Type").WithExposedHeaders("X-ServerPanel-Instance");
        }));
        var app = builder.Build();
        PreAuthLimits.FromEnvironment().Use(app);
        LoopbackHostFilter.Use(app);
        app.UseCors();
        AccountHttp.UseHeaders(app, _remote?.Origins ?? []);
        if (_accounts is not null && _remote is not null) AccountHttp.Map(app, () => new AccountServerInfo(_accounts.InstanceId, _accounts.OwnerId, _accounts.IssuerPublicKey),
            submission =>
            {
                if (submission.Operation.ReceiptHash != AccountCrypto.Hash(submission.ReceiptToken)) throw new UnauthorizedAccessException();
                return _accounts.Handle(submission.Operation, "direct");
            }, _accounts.Receipt, "PanelRead");
        PanelRemoteApi.Map(app, _remote, _registry, _services, _control, _accounts);
        app.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            service = "ServerPanel",
            storage = _registry.IsPersistent ? "sqlite" : "memory",
        }));
        app.MapGet("/api/hosts", () => Results.Ok(_registry.GetHosts()));
        app.MapGet("/api/summary", () => Results.Ok(_registry.GetSummary()));
        app.MapGet("/api/storage", () => Results.Ok(_registry.GetStorageInfo()));
        app.MapGet("/api/messages", (int? limit) => Results.Ok(_registry.GetMessages(limit: limit ?? 100)));
        app.MapGet("/api/hosts/{id}/output", (string id, int? limit) => Results.Ok(_registry.GetOutput(id, limit ?? 500)));
        app.MapPost("/api/hosts/{id}/output", (string id, OutputBatchRequest request) =>
        {
            try { _registry.RecordOutput(id, request); return Results.NoContent(); }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        app.MapGet("/api/hosts/{id}/messages", (string id, int? limit) =>
            Results.Ok(_registry.GetMessages(id, limit ?? 100)));
        app.MapPost("/api/hosts/{id}/messages", (string id, HostMessageRequest request) =>
        {
            try { return Results.Ok(_registry.RecordMessage(id, request)); }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        app.MapGet("/api/hosts/{id}/history", (string id, int? limit) =>
            Results.Ok(_registry.GetHeartbeatHistory(id, limit ?? 120)));
        app.MapGet("/api/hosts/{id}/commands/history", (string id, int? limit) =>
            Results.Ok(_registry.GetCommandHistory(id, limit ?? 100)));
        app.MapPost("/api/hosts/{id}/heartbeat", (string id, HeartbeatRequest heartbeat) =>
        {
            try { return Results.Ok(_registry.RecordHeartbeat(id, heartbeat)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/hosts/{id}/commands", (string id, CommandRequest command) =>
        {
            try { return Results.Accepted(value: _registry.EnqueueCommand(id, command.Action, command.Input, command.SessionId)); }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        app.MapGet("/api/hosts/{id}/commands", (string id, string? sessionId) =>
        {
            try { return Results.Ok(_registry.LeaseCommands(id, sessionId: sessionId)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        app.MapPost("/api/hosts/{id}/commands/{commandId}/ack", (string id, string commandId, CommandAcknowledgement? acknowledgement) =>
        {
            if (acknowledgement is null || string.IsNullOrWhiteSpace(acknowledgement.LeaseToken))
                return Results.BadRequest(new { error = "A leaseToken is required." });
            try
            {
                return _registry.AcknowledgeCommand(id, commandId, acknowledgement)
                    ? Results.NoContent()
                    : Results.Conflict(new { error = "Command lease is missing, expired, cancelled, already acknowledged, or sessionId does not match." });
            }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            _application = app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Hosting internals may capture the caller's synchronization context before our first await.
    public ValueTask DisposeAsync() => new(Task.Run(DisposeCoreAsync));

    private async Task DisposeCoreAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            var app = _application;
            _application = null;
            if (app is null) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await app.StopAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally { await app.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _lifecycle.Release(); }
    }
}
