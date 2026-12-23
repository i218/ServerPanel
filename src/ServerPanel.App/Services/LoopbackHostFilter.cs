using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ServerPanel.App.Services;

/// <summary>
/// Rejects requests to the unauthenticated legacy API unless the Host header names the loopback interface.
/// A web page can use DNS rebinding to reach 127.0.0.1 under its own domain; the browser then sends that domain
/// as Host, so this check keeps such pages from reading hosts or queueing commands.
/// Authenticated /api/v1 routes may sit behind a TLS proxy with a public Host and are not filtered here.
/// </summary>
public static class LoopbackHostFilter
{
    public static void Use(WebApplication app) => app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/api/v1") && !IsLoopbackHost(context.Request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "The local API accepts only localhost, 127.0.0.1 or [::1] as Host." });
            return;
        }
        await next(context);
    });

    public static bool IsLoopbackHost(HostString host) =>
        host.HasValue && host.Host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "[::1]" or "::1";
}
