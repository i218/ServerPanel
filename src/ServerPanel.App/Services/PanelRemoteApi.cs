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
        var source = new PanelSnapshotSource(options.InstanceId, registry, services);
        var group = app.MapGroup("/api/v1/panel").RequireCors("PanelRead");
        group.MapGet("/info", source.Info);
        group.MapGet("/snapshot", source.Capture);
    }
}
