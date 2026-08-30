using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class PanelApiServer : IAsyncDisposable
{
    private readonly HostRegistry _registry;
    private WebApplication? _application;

    public PanelApiServer(HostRegistry registry) => _registry = registry;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_application is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.ListenLocalhost(5088));
        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "ServerPanel" }));
        app.MapGet("/api/hosts", () => Results.Ok(_registry.GetHosts()));
        app.MapGet("/api/summary", () => Results.Ok(_registry.GetSummary()));
        app.MapPost("/api/hosts/{id}/heartbeat", (string id, HeartbeatRequest heartbeat) =>
        {
            try { return Results.Ok(_registry.RecordHeartbeat(id, heartbeat)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapPost("/api/hosts/{id}/commands", (string id, CommandRequest command) =>
        {
            try { return Results.Accepted(value: _registry.EnqueueCommand(id, command.Action)); }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        app.MapGet("/api/hosts/{id}/commands", (string id) => Results.Ok(_registry.DequeueCommands(id)));
        _application = app;
        await app.StartAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_application is null) return;
        await _application.StopAsync();
        await _application.DisposeAsync();
        _application = null;
    }
}
