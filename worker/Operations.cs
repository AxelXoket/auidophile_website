using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Npgsql;

internal static class Operations
{
    internal static NpgsqlDataSource WorkerSource(NpgsqlConnectionStringBuilder settings) =>
        new NpgsqlDataSourceBuilder(settings.ConnectionString) { Name = "catalog.worker" }.Build();

    private static readonly Meter Meter = new("Catalog.Worker");
    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("catalog.worker.runs");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("catalog.worker.duration", "s",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.005,0.01,0.025,0.05,0.1,0.2,0.25,0.3,0.35,0.4,0.5,0.75,1,2.5,5,10,30,60]
        });

    public static async Task<string> Measure(string stage, Func<CancellationToken, Task<string>> work, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var result = await work(cancel);
            outcome = result switch
            {
                "notified" or "evaluated" or "idle" or "queued" or "published" or "unchanged" or
                "expired" or "imported" or "rejected" or "stale" or "invalid" or "busy" or
                "unavailable" or "withdrawn" or "timeout" => result,
                _ => "other"
            };
            return result;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            var operation = stage is "notify" or "collect" or "publish" or "discover" or "expire" ? stage : "other";
            TagList tags = new() { { "operation", operation }, { "outcome", outcome } };
            var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            Runs.Add(1, tags);
            Duration.Record(seconds, tags);
        }
    }

    private const string Observer = """
        SELECT current_user=session_user AND rolcanlogin AND NOT
            (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls)
            AND pg_catalog.pg_has_role(r.oid,'catalog_observer','USAGE')
            AND NOT EXISTS (SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid
                AND (m.roleid<>'catalog_observer'::regrole OR m.admin_option))
            AND NOT EXISTS (
                SELECT FROM pg_catalog.pg_class t JOIN pg_catalog.pg_namespace n ON n.oid=t.relnamespace
                WHERE t.relkind IN ('r','p','v','m','f')
                    AND (n.nspowner='catalog_migration'::regrole OR n.nspname IN (
                        'rights','projection','read_model','accounts','ingestion','research','billing',
                        'catalog_text','alerts','membership','operations','payments'))
                    AND (pg_catalog.has_any_column_privilege(t.oid,'SELECT,INSERT,UPDATE,REFERENCES')
                        OR pg_catalog.has_table_privilege(t.oid,'DELETE,TRUNCATE,TRIGGER,MAINTAIN')))
        FROM pg_catalog.pg_roles r WHERE rolname=session_user
        """;

    // Validate the entire document before printing anything, including after a schema upgrade.
    private static bool Valid(string mode, string payload)
    {
        bool Counts(JsonElement item, params string[] keys)
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != keys.Length) return false;
            foreach (var key in keys)
            {
                var optional = key.EndsWith('?');
                if (!item.TryGetProperty(optional ? key[..^1] : key, out var value)) return false;
                if (optional && value.ValueKind == JsonValueKind.Null) continue;
                if (value.ValueKind != JsonValueKind.Number || !value.GetRawText().All(char.IsAsciiDigit)) return false;
                if (mode == "payments" && !value.TryGetInt64(out _)) return false;
            }
            return true;
        }

        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth=3, AllowDuplicateProperties=false });
        var root = document.RootElement;
        if (mode == "payments") return Counts(root,"pending","failed","captured","oldestPendingSeconds?",
            "invalidPendingTimes","amountDifferences","currencyDifferences","refundMismatches",
            "warnings","open","won","lost","withdrawn","reversed");
        if (mode == "costs") return Counts(root, "reserved","reservedMicros","released","settled","partial",
            "spentMicros","unresolved","unknownAmounts","observedMicros?");
        return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 4 &&
            root.TryGetProperty("research", out var jobs) &&
            Counts(jobs,"queued","oldestSeconds?","invalidTimes","running","expiredLeases","expiredChats") &&
            root.TryGetProperty("watchesDue", out var watches) && watches.ValueKind == JsonValueKind.Number &&
            watches.TryGetInt64(out var due) && due >= 0 &&
            root.TryGetProperty("feeds", out var feeds) &&
            Counts(feeds,"authorized","pending","failing","unchecked","invalidTimes","stale") &&
            root.TryGetProperty("publication", out var feedsOut) &&
            Counts(feedsOut,"pending","blocked","overdue","invalidTimes","oldestSeconds?","published","rejected",
                "samples","invalidSamples","queueP95Ms?","receiptP95Ms?");
    }

    internal static bool IsSummary(string mode) => mode is "stats" or "costs" or "payments";

    public static async Task<int> Print(string mode, string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection) || !IsSummary(mode)) return 2;
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection)
            {
                Pooling = false, Timeout = 5, CommandTimeout = 5, SearchPath = "pg_catalog"
            };
            if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Username) ||
                string.IsNullOrWhiteSpace(settings.Database) ||
                settings.Host is not ("127.0.0.1" or "::1") && settings.SslMode != SslMode.VerifyFull)
                return 2;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var source = new NpgsqlDataSourceBuilder(settings.ConnectionString)
                { Name = "catalog.observer" }.Build();
            await using var db = await source.OpenConnectionAsync(timeout.Token);
            await using var check = new NpgsqlCommand(Observer, db);
            if (await check.ExecuteScalarAsync(timeout.Token) is not true) return Unavailable();
            var sql = mode switch
            {
                "payments" => "SELECT operations.payments()::text",
                "costs" => "SELECT operations.costs()::text",
                _ => "SELECT operations.stats()::text"
            };
            await using var command = new NpgsqlCommand(sql, db);
            if (await command.ExecuteScalarAsync(timeout.Token) is not string payload || !Valid(mode, payload))
                return Unavailable();
            Console.WriteLine(payload);
            return 0;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("Invalid observer configuration.");
            return 2;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or JsonException or
            IOException or TimeoutException or OperationCanceledException)
        {
            return Unavailable();
        }

        static int Unavailable()
        {
            Console.Error.WriteLine("Operation summary unavailable.");
            return 1;
        }
    }
}
