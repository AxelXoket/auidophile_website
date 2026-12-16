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
        bool wireless = task.Intent.Topics.Contains("wireless");
        var selected = variants.Where(v => !wireless || v.Form == "wireless-in-ear")
            .Take(5).Select(v => new CatalogChoice(v.Id, wireless ? "wireless" : "catalog")).ToArray();
        var answer = task.Intent.Maximum != null
            ? new ResearchReport(task.Intent.Lang, [], ["price"])
            : new ResearchReport(task.Intent.Lang, selected, ["evidence"]);
        return Task.FromResult(new ProviderReply("Completed", 0, answer));
    }
}
