using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ServerPanel.Connection;
using ServerPanel.RemoteControl;
using ServerPanel.Security;

namespace ServerPanel.App.Services;

internal static class PanelRemoteApi
{
    public static void Map(WebApplication app, PanelRemoteOptions? options, HostRegistry registry,
        ManagedServiceManager? services, PanelControlService? control, AccountAuthority? accounts)
    {
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api/v1/panel")) { await next(context); return; }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (options is null) { context.Response.StatusCode = 404; return; }
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length != 0 && !options.Origins.Contains(origin, StringComparer.Ordinal))
            { context.Response.StatusCode = 403; return; }
            var authorization = context.Request.Headers.Authorization.ToString();
            var token = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization[7..] : "";
            var session = accounts?.ValidateSession(token);
            var isController = accounts is not null ? session?.Role is "owner" or "operator" : options.ControlKey?.Authorizes(authorization) == true;
            var commandPath = context.Request.Path.StartsWithSegments("/api/v1/panel/commands");
            if (commandPath && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = 64 * 1024;
            if (!(isController || !commandPath && (accounts is not null ? session is not null : options.Authorizes(authorization))))
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }
            context.Response.Headers["X-ServerPanel-Instance"] = options.InstanceId.ToString();
            await next(context);
        });
        if (options is null) return;
        var source = new PanelSnapshotSource(options.InstanceId, registry, services, control, accounts);
        var group = app.MapGroup("/api/v1/panel").RequireCors("PanelRead");
        group.MapGet("/info", source.Info);
        group.MapGet("/snapshot", source.Capture);
        if (control is not null && (options.ControlKey is not null || accounts is not null))
        {
            group.MapPost("/commands", (HttpContext context, ControlRequest request) =>
            {
                if (accounts is not null && context.Request.Headers.Authorization.ToString() != "Bearer " + request.Proof?.SessionToken) return Results.Unauthorized();
                try { return Results.Json(control.Accept(request), statusCode: 202); }
                catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
                catch (ControlConflictException) { return Results.Conflict(new { error = "Request ID already has a different payload." }); }
                catch (ControlCapacityException) { return Results.StatusCode(429); }
                catch (ArgumentException) { return Results.BadRequest(new { error = "Invalid control request." }); }
            });
            group.MapGet("/commands/{id:guid}", (Guid id) => control.Get(id) is { } result ? Results.Ok(result) : Results.NotFound());
        }
    }
}
