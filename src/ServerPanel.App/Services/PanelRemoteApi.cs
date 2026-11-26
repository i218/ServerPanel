using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ServerPanel.Connection;

namespace ServerPanel.App.Services;

internal static class PanelRemoteApi
{
    public static void Map(WebApplication app, PanelRemoteOptions? options, HostRegistry registry,
        ManagedServiceManager? services)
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
            if (!options.Authorizes(context.Request.Headers.Authorization.ToString()))
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }
            context.Response.Headers["X-ServerPanel-Instance"] = options.InstanceId.ToString();
            await next(context);
        });
        if (options is null) return;
        var group = app.MapGroup("/api/v1/panel").RequireCors("PanelRead");
        group.MapGet("/info", () => new PanelInfo(1, options.InstanceId,
            typeof(PanelRemoteApi).Assembly.GetName().Version?.ToString(3) ?? "unknown", ["snapshot"]));
        group.MapGet("/snapshot", () => new PanelSnapshot(options.InstanceId, DateTimeOffset.UtcNow,
            registry.GetHosts().Select(host => new PanelHost(host.Id, host.Name, host.Category, host.Health,
                host.LastSeenUtc, host.CpuPercent, host.MemoryMb, host.RequestsPerMinute,
                host.ErrorRatePercent, host.UptimeSeconds)).ToArray(),
            services?.GetServices().Select(service => new PanelService(service.Profile.Id, service.Profile.Name,
                service.Profile.Category, service.IsRunning)).ToArray() ?? []));
    }
}
