using System.Text.Json;
using Catalog.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Intelligence;

public sealed record ProviderReply(string Outcome, long? SpentMicros, ResearchReport? Report)
{
    internal string[]? Links { get; init; }
}
public interface IResearchProvider
{
    string Route { get; }
    Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct);
}

public sealed class ResearchWorker(NpgsqlDataSource data, IResearchProvider provider)
{
    internal static NpgsqlDataSource CreateSource(NpgsqlConnectionStringBuilder database) =>
        new NpgsqlDataSourceBuilder(database.ConnectionString) { Name = "research" }.Build();

    private sealed record Context(long Rights, long Version, Variant[] Variants, string Proof, bool Missing,
        string Route, long Ceiling, string Operation, ResearchIntent Intent);

    public async Task<ResearchTask?> Claim(CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("SELECT * FROM research.claim($1)");
        cmd.Parameters.AddWithValue(provider.Route);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        return new(rows.GetGuid(0), rows.GetInt64(1), rows.GetString(2),
            JsonSerializer.Deserialize<ResearchIntent>(rows.GetString(3), ResearchJson.Options)!, rows.GetInt64(4));
    }

    private NpgsqlCommand Command(string sql, ResearchTask task)
    {
        var cmd = data.CreateCommand(sql);
        cmd.Parameters.AddWithValue(task.Id);
        cmd.Parameters.AddWithValue(task.Generation);
        return cmd;
    }

    public async Task<string> RunOnce(CancellationToken ct)
    {
        var task = await Claim(ct);
        return task == null ? "idle" : await Execute(task, ct);
    }

    public async Task<string> Execute(ResearchTask task, CancellationToken ct)
    {
        await using var context = Command("SELECT research.context($1,$2)::text", task);
        if (await context.ExecuteScalarAsync(ct) is not string raw) return "stale";
        var snapshot = JsonSerializer.Deserialize<Context>(raw, ResearchJson.Options)!;
        if (snapshot.Route!=provider.Route) return "stale";
        task=task with { CeilingMicros=snapshot.Ceiling, Operation=snapshot.Operation, Intent=snapshot.Intent };
        if (snapshot.Missing || provider.Route!="local" &&
            (task.Intent.Preferences != null ||
             provider is not OpenRouterProvider router || !router.Allows(task.CeilingMicros,snapshot.Variants)))
            return await Finish(task, new("Failed", 0, null), ct);

        var discovery=provider as OpenRouterProvider;
        SearchScope? scope=null;
        if (discovery?.NeedsLookup(task)==true)
        {
            await using var lookup=Command("SELECT research.lookup($1,$2)::text",task);
            if (await lookup.ExecuteScalarAsync(ct) is string source)
            {
                scope=JsonSerializer.Deserialize<SearchScope>(source,ResearchJson.Options);
                if (scope==null || !discovery.AllowsLookup(task,snapshot.Variants,scope))
                    return await Finish(task,new("Failed",0,null),ct);
            }
        }
        await using var send = Command(scope==null ? "SELECT research.dispatch($1,$2,$3,$4,$5)"
            : "SELECT research.dispatch_lookup($1,$2,$3,$4,$5,$6)", task);
        send.Parameters.AddWithValue(snapshot.Rights);
        send.Parameters.AddWithValue(snapshot.Version);
        send.Parameters.AddWithValue(snapshot.Proof);
        if (scope!=null) send.Parameters.AddWithValue(scope.Key);
        if (await send.ExecuteScalarAsync(ct) is not true) return "stale";

        ProviderReply result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var input = task with { Intent = task.Intent with { Preferences = null } };
            var pending = scope==null ? provider.Run(input,snapshot.Variants,deadline.Token)
                : discovery!.Send(input,snapshot.Variants,scope,deadline.Token);
            var reply = await pending.WaitAsync(deadline.Token);
            result = ValidateReply(task, snapshot.Variants, reply);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException
            or TimeoutException or JsonException)
        {
            result = new("Interrupted", null, null);
        }
        // A cancellation after dispatch must not cause the next worker to send again.
        using var final = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await Finish(task, result, final.Token,scope!=null);
    }

    internal static ProviderReply ValidateReply(ResearchTask task, Variant[] products, ProviderReply reply)
    {
        if (reply.Outcome is not ("Completed" or "Failed" or "Interrupted") ||
            reply.SpentMicros < 0 || reply.SpentMicros > task.CeilingMicros ||
            reply.Outcome == "Completed" && (reply.SpentMicros == null || !Valid(task, products, reply.Report)))
            return new("Failed", reply.SpentMicros >= 0 ? reply.SpentMicros : null, null);
        return reply.Outcome == "Completed" ? reply : reply with { Report = null };
    }

    private static bool Valid(ResearchTask task, Variant[] products, ResearchReport? answer) =>
        answer is { Choices.Length: <= 5, Gaps.Length: <= 12 } && answer.Lang == task.Intent.Lang &&
        (answer.Choices.Length > 0 || answer.Gaps.Length > 0) &&
        (task.Intent.Preferences == null ||
            answer.Choices.Select(c => c?.VariantId).SequenceEqual(products.Take(5).Select(p => p.Id))) &&
        (task.Intent.Maximum == null || (answer.Choices.Length == 0 ? answer.Gaps.Contains("price")
            : answer.Choices.All(c => c?.Reason == "within-budget"))) &&
        answer.Choices.All(c => c != null && products.Any(p => p.Id == c.VariantId &&
            (!task.Intent.Topics.Contains("wireless") || p.Form == "wireless-in-ear") && (c.Reason switch
        {
            "within-budget" => task.Intent.Maximum != null && task.Intent.Destination != null,
            "catalog" => true,
            "reference" => task.Intent.VariantIds.Contains(c.VariantId),
            "wireless" => p.Form == "wireless-in-ear",
            _ => false
        }))) &&
        answer.Choices.Select(c => c.VariantId).Distinct().Count() == answer.Choices.Length &&
        answer.Gaps.All(g => g is "price" or "measurement" or "evidence" or "availability" or "preferences");

    private async Task<string> Finish(ResearchTask task, ProviderReply reply, CancellationToken ct, bool lookup=false)
    {
        await using var cmd = Command(lookup ? "SELECT research.finish_lookup($1,$2,$3,$4,$5,$6)"
            : "SELECT research.finish($1,$2,$3,$4,$5)", task);
        cmd.Parameters.AddWithValue(reply.Outcome);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Bigint, (object?)reply.SpentMicros ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, reply.Report == null ? DBNull.Value :
            JsonSerializer.Serialize(reply.Report, ResearchJson.Options));
        if (lookup) cmd.Parameters.AddWithValue(reply.Links ?? Array.Empty<string>());
        return await cmd.ExecuteScalarAsync(ct) is true ? "processed" : "stale";
    }
}
