using Catalog.Contracts;
using Catalog.Intelligence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

if (args is not (["local"] or ["local", "--once"]) ||
    Environment.GetEnvironmentVariable("RESEARCH_DATABASE") is not { Length: > 0 } connection)
{
    Console.Error.WriteLine("Set RESEARCH_DATABASE and choose local or local --once.");
    return 2;
}
var database = new NpgsqlConnectionStringBuilder(connection);
if (database.Host is not ("127.0.0.1" or "::1") && database.SslMode != SslMode.VerifyFull)
    throw new InvalidOperationException("Remote PostgreSQL requires SSL Mode=VerifyFull.");
await using var data = NpgsqlDataSource.Create(database.ConnectionString);
var worker = new ResearchWorker(data, new LocalResearch());
if (args.Length == 2)
{
    Console.WriteLine(await worker.RunOnce(CancellationToken.None));
    return 0;
}
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Services.AddHostedService(_ => new ResearchLoop(worker));
using var host = builder.Build();
await host.RunAsync();
return 0;

internal sealed class ResearchLoop(ResearchWorker worker) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await worker.RunOnce(stoppingToken) == "processed") continue;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                Console.Error.WriteLine("Research storage unavailable.");
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}

public sealed class LocalResearch : IResearchProvider
{
    public string Route => "local";

    public Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderReply("Completed", 0, Explain(task, variants)));
    }

    internal static ResearchReport Explain(ResearchTask task, Variant[] variants)
    {
        bool wireless = task.Intent.Topics.Contains("wireless");
        bool limited = task.Intent.Maximum != null;
        var selected = variants.Where(v => !wireless || v.Form == "wireless-in-ear")
            .Take(5).Select(v => new CatalogChoice(v.Id, limited ? "within-budget" :
                wireless ? "wireless" : task.Intent.VariantIds.Contains(v.Id) ? "reference" : "catalog")).ToArray();
        var gaps = new List<string>();
        if (selected.Length == 0) gaps.Add(limited ? "price" : "availability");
        else
        {
            if (task.Intent.Topics.Any(t => t is "bass" or "vocals" or "treble" or "comfort" or "isolation"))
                gaps.Add("preferences");
            if (task.Intent.Topics.Contains("measurement")) gaps.Add("measurement");
            if (task.Intent.Topics.Contains("price") && task.Intent.Destination == null) gaps.Add("price");
            if (task.Intent.Topics.Length == 0) gaps.Add("evidence");
        }
        return new ResearchReport(task.Intent.Lang, selected, [.. gaps]);
    }
}
