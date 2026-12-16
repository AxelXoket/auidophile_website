using System.Text.Json;
using Catalog.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Intelligence;

public sealed record ProviderReply(string Outcome, long? SpentMicros, ResearchReport? Report);
public interface IResearchProvider
{
    string Route { get; }
    Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct);
}

public sealed class ResearchWorker(NpgsqlDataSource data, IResearchProvider provider)
{
    private sealed record Context(long Rights, long Version, Variant[] Variants);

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
        if (snapshot.Variants.Length == 0 ||
            task.Intent.VariantIds.Except(snapshot.Variants.Select(x => x.Id)).Any())
            return await Finish(task, new("Failed", 0, null), ct);

        await using var send = Command("SELECT research.dispatch($1,$2,$3,$4)", task);
        send.Parameters.AddWithValue(snapshot.Rights);
        send.Parameters.AddWithValue(snapshot.Version);
        if (await send.ExecuteScalarAsync(ct) is not true) return "stale";

        ProviderReply result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            result = await provider.Run(task, snapshot.Variants, deadline.Token).WaitAsync(deadline.Token);
            if (result.Outcome is not ("Completed" or "Failed" or "Interrupted") ||
                result.SpentMicros < 0 || result.SpentMicros > task.CeilingMicros ||
                result.Outcome == "Completed" && !Valid(task, snapshot.Variants, result.Report))
                result = new("Failed", result.SpentMicros >= 0 ? result.SpentMicros : null, null);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException
            or TimeoutException or JsonException)
        {
            result = new("Interrupted", null, null);
        }
        // A cancellation after dispatch must not cause the next worker to send again.
        using var final = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await Finish(task, result, final.Token);
    }

    private static bool Valid(ResearchTask task, Variant[] products, ResearchReport? answer) =>
        answer is { Choices.Length: <= 5, Gaps.Length: <= 12 } && answer.Lang == task.Intent.Lang &&
        (answer.Choices.Length > 0 || answer.Gaps.Length > 0) &&
        (task.Intent.Maximum == null || answer.Choices.Length == 0 && answer.Gaps.Contains("price")) &&
        answer.Choices.All(c => c != null && products.Any(p => p.Id == c.VariantId && (c.Reason switch
        {
            "catalog" => true,
            "reference" => task.Intent.VariantIds.Contains(c.VariantId),
            "wireless" => p.Form == "wireless-in-ear",
            _ => false
        }))) &&
        answer.Choices.Select(c => c.VariantId).Distinct().Count() == answer.Choices.Length &&
        answer.Gaps.All(g => g is "price" or "measurement" or "evidence" or "availability" or "preferences");

    private async Task<string> Finish(ResearchTask task, ProviderReply reply, CancellationToken ct)
    {
        await using var cmd = Command("SELECT research.finish($1,$2,$3,$4,$5)", task);
        cmd.Parameters.AddWithValue(reply.Outcome);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Bigint, (object?)reply.SpentMicros ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, reply.Report == null ? DBNull.Value :
            JsonSerializer.Serialize(reply.Report, ResearchJson.Options));
        return await cmd.ExecuteScalarAsync(ct) is true ? "processed" : "stale";
    }
}
