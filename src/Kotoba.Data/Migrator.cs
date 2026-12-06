using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kotoba.Data;

/// <summary>
/// Applies the embedded SQL migrations (Migrations/NNNN_name.sql) in order as the owner role, then
/// makes sure the non-owner app role exists with the right grants. Idempotent.
/// </summary>
public sealed partial class Migrator(DataOptions options, ILogger<Migrator> logger)
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.OwnerConnectionString))
            throw new InvalidOperationException("ConnectionStrings:Owner is not configured");
        await using var conn = new NpgsqlConnection(options.OwnerConnectionString);
        await conn.OpenAsync(ct);

        // Serialize concurrent migrators (the api and a `compose run --rm api …` starting at once). Taken
        // before the CREATE TABLE: two concurrent "create table if not exists" can still collide.
        await Exec(conn, "select pg_advisory_lock(hashtext('kotoba_migrate'))", ct);
        try
        {
            await Exec(conn, """
                create table if not exists schema_migrations (
                    version    text primary key,
                    applied_at timestamptz not null default now()
                )
                """, ct);
            var applied = new HashSet<string>();
            await using (var cmd = new NpgsqlCommand("select version from schema_migrations", conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct)) applied.Add(r.GetString(0));
            }

            var asm = typeof(Migrator).Assembly;
            var scripts = asm.GetManifestResourceNames()
                .Where(n => n.StartsWith("Kotoba.Data.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            foreach (var name in scripts)
            {
                var version = name["Kotoba.Data.Migrations.".Length..^".sql".Length];
                if (applied.Contains(version)) continue;
                var sql = await ReadResource(asm, name);
                logger.LogInformation("Applying migration {Version}", version);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var cmd = new NpgsqlCommand(sql, conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
                await using (var cmd = new NpgsqlCommand("insert into schema_migrations (version) values (@v)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("v", version);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            await EnsureAppRoleAsync(conn, ct);
        }
        finally
        {
            await Exec(conn, "select pg_advisory_unlock(hashtext('kotoba_migrate'))", ct);
        }
    }

    private async Task EnsureAppRoleAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var role = options.AppRoleName;
        if (!IdentifierRegex().IsMatch(role)) throw new InvalidOperationException($"Invalid app role name '{role}'");
        var db = conn.Database;
        var exists = false;
        await using (var cmd = new NpgsqlCommand("select 1 from pg_roles where rolname = @r", conn))
        {
            cmd.Parameters.AddWithValue("r", role);
            exists = await cmd.ExecuteScalarAsync(ct) is not null;
        }
        var password = options.AppRolePassword;
        if (!exists)
        {
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException($"Role {role} does not exist and no app role password is configured");
            await Exec(conn, $"create role {role} login nosuperuser nocreatedb nocreaterole nobypassrls password {Literal(password)}", ct);
            logger.LogInformation("Created role {Role}", role);
        }
        else if (!string.IsNullOrEmpty(password))
        {
            await Exec(conn, $"alter role {role} with login nobypassrls password {Literal(password)}", ct);
        }

        await Exec(conn, $"""
            grant connect on database "{db.Replace("\"", "\"\"", StringComparison.Ordinal)}" to {role};
            grant usage on schema public to {role};
            grant select, insert, update, delete on all tables in schema public to {role};
            grant usage, select on all sequences in schema public to {role};
            grant execute on all functions in schema public to {role};
            alter default privileges in schema public grant select, insert, update, delete on tables to {role};
            alter default privileges in schema public grant usage, select on sequences to {role};
            alter default privileges in schema public grant execute on functions to {role};
            revoke all on schema_migrations from {role};
            """, ct);
    }

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> ReadResource(Assembly asm, string name)
    {
        await using var s = asm.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        using var reader = new StreamReader(s);
        return await reader.ReadToEndAsync();
    }
}
