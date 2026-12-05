using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core;
using Kotoba.Core.Contracts;

namespace Kotoba.Api.Endpoints;

/// <summary>/grammar, /user-grammar, /grammar-examples, /sentences/explain (docs/api.md "Grammar").</summary>
public static class GrammarEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var grammar = api.MapGroup("/grammar").RequireAuthorization();
        grammar.MapGet("", (HttpRequest http, GrammarService svc, CancellationToken ct) => svc.ListAsync(http, ct));
        grammar.MapGet("/{id:int}", (int id, GrammarService svc, CancellationToken ct) => svc.DetailAsync(id, ct));
        grammar.MapPost("/{id:int}/add", async (int id, AddGrammarRequest? req, GrammarService svc, CancellationToken ct) =>
        {
            var (mine, created) = await svc.AddAsync(id, req ?? new AddGrammarRequest(null, null), ct);
            return created ? Results.Json(mine, KotobaJson.Options, statusCode: 201) : Results.Ok(mine);
        });
        grammar.MapPost("/mark-known", (MarkKnownRequest req, GrammarService svc, CancellationToken ct) =>
            svc.MarkKnownAsync(req.Level ?? throw ApiException.Validation("level 不能为空"), ct));

        var mine = api.MapGroup("/user-grammar").RequireAuthorization();
        mine.MapPatch("/{id:long}", (long id, UserGrammarPatch patch, GrammarService svc, CancellationToken ct) => svc.PatchAsync(id, patch, ct));
        mine.MapDelete("/{id:long}", async (long id, GrammarService svc, CancellationToken ct) =>
        {
            await svc.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        mine.MapPost("/{id:long}/examples", (long id, GrammarSentenceInput req, GrammarService svc, CancellationToken ct) => svc.AddExampleAsync(id, req, ct));

        api.MapDelete("/grammar-examples/{id:long}", async (long id, GrammarService svc, CancellationToken ct) =>
        {
            await svc.DeleteExampleAsync(id, ct);
            return Results.NoContent();
        }).RequireAuthorization();

        api.MapPost("/sentences/explain", (ExplainSentenceRequest req, GrammarService svc, CancellationToken ct) => svc.ExplainAsync(req, ct)).RequireAuthorization();
    }
}
