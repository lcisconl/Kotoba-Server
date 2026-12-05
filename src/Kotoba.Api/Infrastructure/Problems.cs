using System.Text.Json;
using Kotoba.Core;
using Kotoba.Core.Contracts;

namespace Kotoba.Api.Infrastructure;

/// <summary>Error codes the client understands (docs/api.md) plus a few server-side ones.</summary>
public static class ErrorCodes
{
    public const string InvalidCredentials = "invalid_credentials";
    public const string InviteInvalid = "invite_invalid";
    public const string UsernameTaken = "username_taken";
    public const string TokenExpired = "token_expired";
    public const string RefreshInvalid = "refresh_invalid";
    public const string QuotaExceeded = "quota_exceeded";
    public const string NotFound = "not_found";
    public const string Validation = "validation";
    public const string OcrFailed = "ocr_failed";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string TtsUnavailable = "tts_unavailable";
    public const string FetchFailed = "fetch_failed";
    public const string RateLimited = "rate_limited";
}

/// <summary>Thrown by endpoints/services; rendered as application/problem+json.</summary>
public sealed class ApiException(int status, string code, string title, string? detail = null) : Exception(title)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;

    public static ApiException NotFound(string what = "资源") => new(404, ErrorCodes.NotFound, $"{what}不存在");
    public static ApiException Validation(string detail) => new(400, ErrorCodes.Validation, "输入内容不符合要求", detail);
    public static ApiException Forbidden() => new(403, ErrorCodes.Forbidden, "没有权限");
}

public static class ProblemWriter
{
    public static async Task WriteAsync(HttpContext ctx, int status, string code, string title, string? detail = null)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json; charset=utf-8";
        var problem = new Problem(title, status, detail, code);
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(problem, KotobaJson.Options));
    }
}

/// <summary>Turns ApiException / bad JSON / unexpected errors into problem+json without leaking internals.</summary>
public sealed class ProblemMiddleware(RequestDelegate next, ILogger<ProblemMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (ApiException e)
        {
            await ProblemWriter.WriteAsync(ctx, e.Status, e.Code, e.Title, e.Detail);
        }
        catch (BadHttpRequestException e)
        {
            await ProblemWriter.WriteAsync(ctx, e.StatusCode, ErrorCodes.Validation, "请求格式不正确", e.InnerException is JsonException ? "JSON 无法解析" : null);
        }
        catch (JsonException)
        {
            await ProblemWriter.WriteAsync(ctx, 400, ErrorCodes.Validation, "请求格式不正确", "JSON 无法解析");
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // client went away
        }
        catch (Exception e)
        {
            logger.LogError(e, "Unhandled error on {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
            await ProblemWriter.WriteAsync(ctx, 500, "server", "服务器出错了");
        }
    }
}
