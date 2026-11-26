using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ServerPanel.Connection;

namespace ServerPanel.Security;

public static class AccountHttp
{
    public static void Map(WebApplication app, Func<AccountServerInfo?> info,
        Func<AccountSubmission, AccountReply> submit, Func<Guid, string, AccountReply?> receipt, string cors)
    {
        var group = app.MapGroup("/api/v1/accounts").RequireCors(cors);
        group.MapGet("/info", () => info() is { } value ? Results.Ok(value) : Results.StatusCode(503));
        group.MapPost("/operations", (HttpContext context, AccountSubmission submission) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                if (submission is null || submission.Operation is null || submission.ReceiptToken is null) return Results.BadRequest();
                var result = submit(submission);
                return Results.Json(result, statusCode: result.Status == "Pending" ? 202 : 200);
            }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (AccountOfflineException) { return Results.StatusCode(503); }
            catch (AccountCapacityException) { return Results.StatusCode(429); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
        group.MapGet("/operations/{id:guid}", (HttpContext context, Guid id) =>
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Receipt ", StringComparison.Ordinal) || authorization.Length > 136) return Results.Unauthorized();
            return receipt(id, authorization[8..]) is { } result ? Results.Ok(result) : Results.NotFound();
        });
    }
    public static void UseHeaders(WebApplication app, IReadOnlyList<string> origins)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/v1/accounts"))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 64 * 1024;
                var origin = context.Request.Headers.Origin.ToString();
                if (origin.Length != 0 && !origins.Contains(origin, StringComparer.Ordinal)) { context.Response.StatusCode = 403; return; }
            }
            await next(context);
        });
    }
}
