using System.Security.Claims;
using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core.Contracts;

namespace Kotoba.Api.Endpoints;

/// <summary>/works: long texts imported as chapters and parts (docs/api.md "Works").</summary>
public static class WorkEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var works = api.MapGroup("/works").RequireAuthorization();

        works.MapGet("", async (HttpRequest http, WorkService service, CancellationToken ct) =>
        {
            var (offset, limit) = Paging.Parse(http.Query["cursor"], http.Query["limit"], 20, 100);
            var (items, more) = await service.ListAsync(offset, limit, ct);
            return Results.Ok(new Paged<WorkSummary>(items, more ? Paging.Cursor(offset + limit) : null));
        });

        // multipart: file (.txt) [+ title], or JSON { title?, text }
        works.MapPost("", async (HttpRequest http, WorkService service, ClaimsPrincipal p, CancellationToken ct) =>
        {
            string text;
            string? title;
            if (http.HasFormContentType)
            {
                var form = await http.ReadFormAsync(ct);
                var file = form.Files.GetFile("file") ?? throw ApiException.Validation("缺少文本文件");
                if (file.Length == 0 || file.Length > WorkService.MaxFileBytes) throw ApiException.Validation("文件需小于 12 MB");
                using var ms = new MemoryStream();
                await using (var s = file.OpenReadStream()) await s.CopyToAsync(ms, ct);
                text = WorkService.Decode(ms.ToArray());
                title = form["title"].FirstOrDefault() is { Length: > 0 } t ? t : Path.GetFileNameWithoutExtension(file.FileName);
            }
            else
            {
                var req = await http.ReadFromJsonAsync<CreateWorkRequest>(ct) ?? throw ApiException.Validation("缺少请求体");
                text = req.Text ?? "";
                title = req.Title;
            }
            var id = await service.ImportAsync(p.UserId(), title, text, ct);
            return Results.Json(await service.DetailAsync(id, ct), statusCode: 201);
        }).DisableAntiforgery();

        works.MapGet("/{id:long}", (long id, WorkService service, CancellationToken ct) => service.DetailAsync(id, ct));

        works.MapDelete("/{id:long}", async (long id, WorkService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, ct);
            return Results.NoContent();
        });
    }
}
