using System.Security.Cryptography;
using Npgsql;
using Testcontainers.PostgreSql;
using Catalog.Publication;

public class LocalPostgres : IAsyncDisposable
{
    private readonly Dictionary<string, string> passwords = new();
    private string Password(string role)
    {
        if (!passwords.TryGetValue(role, out var value))
            passwords[role] = value = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        return value;
    }
    private PostgreSqlContainer container = null!;
    private int port;

    protected async Task StartAsync(CancellationToken cancel)
    {
        var endpoint = OperatingSystem.IsWindows() ? "npipe://./pipe/docker_engine" : "unix:///var/run/docker.sock";
        container = new PostgreSqlBuilder("postgres:18.7")
            .WithDockerEndpoint(endpoint)
            .WithImagePullPolicy(_ => false)
            .WithDatabase("catalog_template")
            .WithPassword(Password("postgres"))
            .WithCleanUp(false)
            .WithAutoRemove(true)
            .WithCreateParameterModifier(config =>
            {
                var ports = config.HostConfig?.PortBindings ?? throw new InvalidOperationException("No mapped ports.");
                foreach (var binding in ports.Values.SelectMany(x => x))
                    binding.HostIP = "127.0.0.1";
            })
            .Build();
        await container.StartAsync(cancel);
        port = container.GetMappedPublicPort(5432);
        await using var admin = new NpgsqlConnection(Connection("catalog_template"));
        await admin.OpenAsync(cancel);
        if (admin.PostgreSqlVersion != new Version(18, 7))
            throw new InvalidOperationException($"Expected PostgreSQL 18.7, found {admin.PostgreSqlVersion}.");
        async Task Run(string sql)
        {
            await using var command = new NpgsqlCommand(sql, admin);
            await command.ExecuteNonQueryAsync(cancel);
        }
        var assembly = typeof(LocalPostgres).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            using var input = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await Run(await input.ReadToEndAsync(cancel));
        }
        foreach (var role in new[] { "reader", "projection", "rights", "account", "ingestion", "intelligence", "billing", "alerts", "checks", "membership", "observer" })
            await Run($"CREATE ROLE test_{role} LOGIN PASSWORD '{Password("test_" + role)}' IN ROLE catalog_{role}");
    }

    public string Connection(string database, string role = "postgres") => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = port, Username = role, Password = Password(role), Database = database,
        Pooling = false, SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 10
    }.ConnectionString;

    public async Task<NpgsqlDataSource> StartDemoAsync(IReadOnlyDictionary<string, Catalog.Contracts.ProductPhoto> photos)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cancel = timeout.Token;
        await StartAsync(cancel);
        var now = DateTimeOffset.UtcNow;
        var snapshot = DemoServer.Seed(now, photos).Read(now);
        await using var rights = new NpgsqlConnection(Connection("catalog_template", "test_rights"));
        await using var writer = new NpgsqlConnection(Connection("catalog_template", "test_projection"));
        await rights.OpenAsync(cancel);
        await writer.OpenAsync(cancel);
        foreach (var (key, grant) in snapshot.Grants)
            await PostgresPublisher.ChangeGrantAsync(rights, key, grant, cancel);
        await PostgresPublisher.PublishAsync(writer, snapshot, cancel);
        var reader = new NpgsqlConnectionStringBuilder(Connection("catalog_template", "test_reader"))
        {
            Pooling = true, MaxPoolSize = 10
        };
        return NpgsqlDataSource.Create(reader.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (container is null) return;
        await container.DisposeAsync();
    }
}
