using Npgsql;
using Yadbc.Host.Connections;
using Yadbc.Host.Hosting;

namespace Yadbc.Host.Dump;

public static class DumpEndpoints
{
    public sealed record ChooseRequest(string ConnectionId, string? Schema, string Format);

    public static void MapDumpEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/dump");

        // Which pg_dump a dump would use (the dialog shows it, or how to get one).
        api.MapGet("/tool", (string? path) => Dumps.Find(path) is { } tool
            ? Results.Ok(new { found = true, tool.Path, tool.Version, tool.Major })
            : Results.Ok(new { found = false, error = string.IsNullOrWhiteSpace(path) ? Dumps.NotFound : Dumps.NotAPgDump(path) }));

        // The native Save dialog; without a window (headless dev) the UI keeps a typed path.
        api.MapPost("/choose", async (ChooseRequest req, Dumps dumps) =>
        {
            var name = dumps.SuggestedName(req.ConnectionId, req.Schema, req.Format);
            var (hasWindow, path) = req.Format == "custom"
                ? await DesktopWindow.ChooseSaveFileAsync("Save the dump", name, "pg_dump archive", ".dump")
                : await DesktopWindow.ChooseSaveFileAsync("Save the dump", name, "SQL script", ".sql");
            return Results.Ok(new { hasWindow, path, suggested = name });
        });

        api.MapPost("/", async (DumpRequest req, Dumps dumps, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await dumps.StartAsync(req, ct));
            }
            catch (Exception e) when (e is DumpException or ConnectException or NpgsqlException or TimeoutException)
            {
                return Results.BadRequest(new { error = e is PostgresException pg ? pg.MessageText : e.Message });
            }
        });

        api.MapGet("/{id}", (string id, Dumps dumps) => dumps.Status(id) is { } s ? Results.Ok(s) : Results.NotFound());

        api.MapDelete("/{id}", (string id, Dumps dumps) => dumps.Cancel(id) ? Results.NoContent() : Results.NotFound());

        api.MapPost("/{id}/reveal", (string id, Dumps dumps) =>
        {
            if (dumps.Status(id) is not { State: "done" } s) return Results.NotFound();
            Dumps.Reveal(s.Path);
            return Results.NoContent();
        });
    }
}
