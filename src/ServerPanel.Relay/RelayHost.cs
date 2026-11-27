using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using ServerPanel.Connection;
using ServerPanel.RemoteControl;
using ServerPanel.Security;

namespace ServerPanel.Relay;

public static class RelayHost
{
    public static WebApplication Build(RelayOptions options, string listenUrl, RelayState? state = null)
    {
        state ??= new RelayState(options);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(RelayHost).Assembly.FullName });
        builder.WebHost.UseUrls(listenUrl);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
            kestrel.Limits.MaxConcurrentConnections = 128;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        builder.Services.AddCors(cors => cors.AddPolicy("Readers", policy =>
        {
            if (options.Origins.Count > 0) policy.WithOrigins(options.Origins.ToArray());
            policy.WithMethods(!options.ControlEnabled ? ["GET"] : ["GET", "POST"])
                .WithHeaders("Authorization", "Content-Type").WithExposedHeaders("X-ServerPanel-Instance");
        }));
        builder.Services.AddRateLimiter(limits =>
        {
            limits.RejectionStatusCode = 429;
            limits.AddFixedWindowLimiter("agent", policy => { policy.PermitLimit = 60; policy.Window = TimeSpan.FromMinutes(1); policy.QueueLimit = 0; });
            limits.AddFixedWindowLimiter("readers", policy => { policy.PermitLimit = 600; policy.Window = TimeSpan.FromMinutes(1); policy.QueueLimit = 0; });
        });
        var app = builder.Build();
        PreAuthLimits.FromEnvironment().Use(app);
        app.UseCors();
        AccountHttp.UseHeaders(app, options.Origins);
        if (options.AccountIssuerPublicKey is not null) AccountHttp.Map(app,
            () => state.AccountDirectory() is { } directory ? new AccountServerInfo(options.InstanceId, directory.OwnerId, options.AccountIssuerPublicKey) : null,
            submission => state.Accounts.Submit(submission), (id, secret) => state.Accounts.Get(id, secret), "Readers");
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var agent = context.Request.Path.StartsWithSegments("/api/v1/relay");
            var reader = context.Request.Path.StartsWithSegments("/api/v1/panel");
            if (options.AccountIssuerPublicKey is not null && context.Request.Path.StartsWithSegments("/api/v1/accounts")) { await next(context); return; }
            if (!agent && !reader) { context.Response.StatusCode = 404; return; }
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length != 0 && (agent || !options.Origins.Contains(origin, StringComparer.Ordinal)))
            { context.Response.StatusCode = 403; return; }
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!agent && options.AccountIssuerPublicKey is not null && state.AccountDirectory() is null) { context.Response.StatusCode = 503; return; }
            var token = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization[7..] : "";
            var account = !agent && options.AccountIssuerPublicKey is not null ? state.AccountSession(token) : null;
            var controller = !agent && (options.AccountIssuerPublicKey is not null ? account?.Role is "owner" or "operator" : options.ControlKey?.Authorizes(authorization) == true);
            var commandPath = context.Request.Path.StartsWithSegments("/api/v1/panel/commands");
            var allowed = agent ? options.AgentKey.Authorizes(authorization)
                : controller || !commandPath && (options.AccountIssuerPublicKey is not null ? account is not null : options.ReaderKey.Authorizes(authorization));
            if (!allowed)
            { context.Response.StatusCode = 401; context.Response.Headers.WWWAuthenticate = "Bearer"; return; }
            context.Response.Headers["X-ServerPanel-Instance"] = options.InstanceId.ToString();
            await next(context);
        });
        app.UseRateLimiter();
        var agents = app.MapGroup("/api/v1/relay").RequireRateLimiting("agent");
        agents.MapPost("/session", (Connection.RelaySession session) => Result(state.Register(session)));
        agents.MapPost("/snapshots", (Connection.RelayUpdate update) => Result(state.Publish(update)));
        agents.MapPost("/disconnect", (Connection.RelaySession session) => Result(state.Disconnect(session)));
        agents.MapPost("/control", (RelayControlExchange exchange) =>
        {
            try { return Results.Ok(state.Exchange(exchange)); }
            catch (RelayOfflineException) { return Results.StatusCode(410); }
            catch (ControlConflictException) { return Results.Conflict(); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
        if (options.AccountIssuerPublicKey is not null) agents.MapPost("/accounts", (RelayAccountExchange exchange) =>
        {
            try { return Results.Ok(state.ExchangeAccounts(exchange)); }
            catch (RelayOfflineException) { return Results.StatusCode(410); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
        var readers = app.MapGroup("/api/v1/panel").RequireCors("Readers").RequireRateLimiting("readers");
        readers.MapGet("/info", () => state.Read() is { } update ? Results.Ok(!options.ControlEnabled
            ? update.Info with { Capabilities = ["snapshot"], ControlSessionId = null } : update.Info) : Offline());
        readers.MapGet("/snapshot", () => state.Read() is { } update ? Results.Ok(!options.ControlEnabled
            ? update.Snapshot with { ControlSessionId = null } : update.Snapshot) : Offline());
        if (options.ControlEnabled)
        {
            readers.MapPost("/commands", (HttpContext context, ControlRequest request) =>
            {
                if (options.AccountIssuerPublicKey is not null && context.Request.Headers.Authorization.ToString() != "Bearer " + request.Proof?.SessionToken) return Results.Unauthorized();
                try { return Results.Json(state.QueueControl(request), statusCode: 202); }
                catch (RelayOfflineException) { return Offline(); }
                catch (ControlConflictException) { return Results.Conflict(); }
                catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
                catch (ControlCapacityException) { return Results.StatusCode(429); }
                catch (ArgumentException) { return Results.BadRequest(); }
            });
            readers.MapGet("/commands/{id:guid}", (Guid id) => state.GetControl(id) is { } result ? Results.Ok(result) : Results.NotFound());
        }
        return app;
    }

    private static IResult Offline() => Results.Json(new { error = "Panel snapshot is unavailable or stale." }, statusCode: 503);
    private static IResult Result(RelayAcceptance status) => status switch
    {
        RelayAcceptance.Accepted => Results.NoContent(),
        RelayAcceptance.Invalid => Results.BadRequest(new { error = "Invalid panel identity or snapshot." }),
        RelayAcceptance.RegistrationLost => Results.StatusCode(410),
        _ => Results.Conflict(new { error = "Active session or update sequence conflict." }),
    };
}
