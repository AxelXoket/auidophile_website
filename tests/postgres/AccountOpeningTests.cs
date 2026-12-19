using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Catalog.Accounts;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("test_account",0)]
    [InlineData("test_reader",1)]
    [InlineData("postgres",1)]
    [InlineData("invalid",2)]
    public async Task AccountProgramChecksAccessBeforeServing(string login, int exit)
    {
        var db = await fixture.CreateDatabase();
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName,"test.pfx");
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await File.WriteAllBytesAsync(file,AccountHost.TestCertificate(password),Cancel);
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(file,password);
            var command = WorkerProcess.Command();
            command.WorkingDirectory = folder.FullName;
            command.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"Accounts.dll"));
            var env = command.Environment;
            using var port = new TcpListener(IPAddress.Loopback,0);
            port.Start();
            var origin = new Uri($"https://{port.LocalEndpoint}/");
            env["ACCOUNT_ORIGIN"] = origin.GetLeftPart(UriPartial.Authority);
            env["ACCOUNT_DATABASE"] = login == "invalid" ? "unknown.field=fixture" : fixture.Connection(db,login);
            env["ACCOUNT_INDEX_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            env["ACCOUNT_KEYRING"] = folder.FullName;
            env["ACCOUNT_CERTIFICATE"] = env["Kestrel__Certificates__Default__Path"] = file;
            env["ACCOUNT_CERTIFICATE_PASSWORD"] = env["Kestrel__Certificates__Default__Password"] = password;
            port.Stop();
            using var server = new WorkerProcess(command);
            if (exit == 0)
            {
                Assert.Equal("Account service started.",await server.Output());
                using var client = LoopbackClient.Create(origin,cert);
                var options = (await Request(client,HttpMethod.Get,"/auth/session",200))!.AsObject();
                Assert.Equal(new[] { "csrfToken", "google" },options.Select(x => x.Key).Order());
                Assert.False((bool)options["google"]!);
                Assert.False(string.IsNullOrWhiteSpace((string?)options["csrfToken"]));
            }
            else await server.Refused(exit,exit == 2 ? "Invalid account database configuration." :
                "Account database unavailable.");
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("Host=127.0.0.1",true)]
    [InlineData("Host=::1",true)]
    [InlineData("Host=db.invalid",false)]
    [InlineData("Host=db.invalid;SSL Mode=Require",false)]
    [InlineData("Host=db.invalid;SSL Mode=VerifyFull",true)]
    [InlineData("Host=127.0.0.1,127.0.0.1;SSL Mode=VerifyFull",false)]
    [InlineData("Host=127.0.0.1;Username=",false)]
    [InlineData("Host=127.0.0.1;Database=",false)]
    [InlineData("Host=;SSL Mode=VerifyFull",false)]
    [InlineData("Malformed=fixture",false)]
    public void AccountConfigurationUsesOneNamedDatabase(string input,bool accepted)
    {
        var settings = AccountDatabase.Configure("Database=fixture;Username=fixture;" + input);
        Assert.Equal(accepted,settings != null);
        if (accepted) Assert.Equal("pg_catalog",settings!.SearchPath);
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("postgres")]
    [InlineData("test_membership")]
    [InlineData("readonly")]
    [InlineData("disabled")]
    [InlineData("unknown")]
    public async Task AccountOpeningRequiresItsWritableDatabase(string scenario)
    {
        var db = await fixture.CreateDatabase();
        var login = scenario is "readonly" or "disabled" or "unknown" ? "test_account" : scenario;
        var settings = new NpgsqlConnectionStringBuilder(fixture.Connection(db,login));
        if (scenario == "readonly") settings.Options = "-c default_transaction_read_only=on";
        if (scenario == "disabled") settings.Options = "-c row_security=off";
        if (scenario == "unknown") settings.Database = "absent_" + db;
        await CheckRefusal(settings.ConnectionString);
    }

    private static async Task CheckRefusal(string connection)
    {
        await using var host = new AccountHost(connection,googleEnabled:false);
        var started = await host.TryStart();
        Assert.False(host.Started);
        Assert.False(started);
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("delegation")]
    [InlineData("additional")]
    [InlineData("indirect")]
    [InlineData("role")]
    [InlineData("bypass")]
    [InlineData("create")]
    public async Task AccountOpeningRequiresDirectEffectiveAccess(string kind)
    {
        var db = await fixture.CreateDatabase();
        var login = "login_" + db;
        var other = "extra_" + db;
        var settings = new NpgsqlConnectionStringBuilder(fixture.Connection(db,login));
        var grant = kind switch
        {
            "inactive" => $"GRANT catalog_account TO {login} WITH INHERIT FALSE",
            "delegation" => $"GRANT catalog_account TO {login} WITH ADMIN TRUE",
            "additional" => $"GRANT catalog_account,{other} TO {login}",
            "indirect" => $"GRANT catalog_account TO {other}; GRANT {other} TO {login}",
            "role" => $"GRANT catalog_account TO {login}; ALTER ROLE {login} IN DATABASE {db} SET role = catalog_account",
            "bypass" => $"GRANT catalog_account TO {login}; ALTER ROLE {login} BYPASSRLS",
            "create" => $"GRANT catalog_account TO {login}; ALTER ROLE {login} CREATEDB",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        await using var admin = await fixture.Connect(db);
        await Execute(admin,$"""
            CREATE ROLE {login} LOGIN PASSWORD '{settings.Password}';
            CREATE ROLE {other} NOLOGIN;
            {grant}
            """);
        await using var check = await fixture.Connect(db,login);
        Assert.Equal(true,await Scalar(check,"SELECT pg_has_role(session_user,'catalog_account','MEMBER')"));
        Assert.Equal(kind != "inactive",await Scalar(check,"SELECT pg_has_role(session_user,'catalog_account','USAGE')"));
        Assert.Equal(kind != "role",await Scalar(check,"SELECT session_user=current_user"));
        await CheckRefusal(settings.ConnectionString);
    }

    [Theory]
    [InlineData("GRANT CREATE ON SCHEMA public TO test_account")]
    [InlineData("GRANT CREATE ON DATABASE {db} TO test_account")]
    [InlineData("GRANT USAGE ON SCHEMA catalog_text TO test_account")]
    [InlineData("GRANT USAGE ON SCHEMA rights TO test_account")]
    [InlineData("GRANT SELECT ON accounts.member TO test_account")]
    [InlineData("GRANT SELECT (id) ON accounts.member TO test_account")]
    [InlineData("GRANT UPDATE (variant_id) ON accounts.collection TO test_account")]
    [InlineData("GRANT DELETE ON read_model.variant_ids TO test_account")]
    [InlineData("GRANT TRUNCATE ON accounts.collection TO test_account")]
    [InlineData("GRANT USAGE ON SEQUENCE accounts.login_order TO test_account")]
    [InlineData("GRANT EXECUTE ON FUNCTION membership.apply_event TO test_account")]
    [InlineData("GRANT EXECUTE ON FUNCTION accounts.begin_login TO test_account")]
    [InlineData("REVOKE DELETE ON accounts.collection FROM catalog_account")]
    [InlineData("REVOKE INSERT ON accounts.collection FROM catalog_account")]
    [InlineData("REVOKE SELECT ON accounts.collection FROM catalog_account")]
    [InlineData("REVOKE SELECT ON read_model.variant_ids FROM catalog_account")]
    [InlineData("REVOKE USAGE ON SCHEMA alerts FROM catalog_account")]
    [InlineData("REVOKE EXECUTE ON FUNCTION accounts.enter_session FROM catalog_account")]
    [InlineData("REVOKE EXECUTE ON FUNCTION accounts.finish_session FROM catalog_account")]
    [InlineData("REVOKE EXECUTE ON FUNCTION membership.status_for FROM catalog_account")]
    [InlineData("REVOKE EXECUTE ON FUNCTION research.enabled FROM catalog_account")]
    [InlineData("REVOKE EXECUTE ON FUNCTION alerts.save FROM catalog_account")]
    [InlineData("ALTER TABLE accounts.collection NO FORCE ROW LEVEL SECURITY")]
    [InlineData("ALTER TABLE accounts.collection DISABLE ROW LEVEL SECURITY")]
    public async Task AccountOpeningChecksEffectivePrivileges(string change)
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await Execute(admin,change.Replace("{db}",db));
        await CheckRefusal(fixture.Connection(db,"test_account"));
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("extra")]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("schema")]
    [InlineData("table")]
    [InlineData("column")]
    [InlineData("insert")]
    [InlineData("delete")]
    [InlineData("function")]
    [InlineData("ownership")]
    [InlineData("unrelated")]
    public async Task AccountOpeningRejectsPrivilegeDrift(string kind)
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await Execute(admin,kind switch
        {
            "renamed" => "ALTER POLICY account_isolation ON accounts.collection RENAME TO unrelated",
            "extra" => "CREATE POLICY extra ON accounts.collection USING (true)",
            "read" => "ALTER POLICY account_isolation ON accounts.collection USING (true)",
            "write" => "ALTER POLICY account_isolation ON accounts.collection WITH CHECK (true)",
            "schema" => "GRANT USAGE ON SCHEMA accounts TO test_account WITH GRANT OPTION",
            "table" => "GRANT SELECT ON accounts.collection TO test_account WITH GRANT OPTION",
            "column" => "GRANT SELECT (account_id) ON accounts.collection TO test_account WITH GRANT OPTION",
            "insert" => "GRANT INSERT (variant_id) ON accounts.collection TO test_account WITH GRANT OPTION",
            "delete" => "GRANT DELETE ON accounts.collection TO test_account WITH GRANT OPTION",
            "function" => "GRANT EXECUTE ON FUNCTION accounts.lookup TO test_account WITH GRANT OPTION",
            "ownership" => "ALTER SCHEMA accounts OWNER TO postgres; GRANT SELECT ON accounts.member TO test_account",
            "unrelated" => "CREATE SCHEMA unrelated; GRANT CREATE ON SCHEMA unrelated TO test_account",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });
        await CheckRefusal(fixture.Connection(db,"test_account"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccountOpeningPreservesPrivateCollections(bool google)
    {
        var db = await Published();
        await using var admin = await fixture.Connect(db);
        const string position = "SELECT (last_value,is_called)::text FROM accounts.login_order";
        var before = await Scalar(admin,position);
        var settings = AccountDatabase.Configure(fixture.Connection(db,"test_account"));
        Assert.NotNull(settings);
        await using var host = new AccountHost(settings.ConnectionString,googleEnabled:google);
        Assert.True(await host.TryStart());
        Assert.True(host.Started);
        Assert.Equal(before,await Scalar(admin,position));
        using var a = await host.Client();
        var options = await Request(a,HttpMethod.Get,"/auth/session",200);
        Assert.Equal(google,(bool)options!["google"]!);
        await Request(a,HttpMethod.Get,"me",401);
        if (!google) return;
        using var b = await host.Client();
        var first = await SignIn(host,a,"831");
        await SignIn(host,b,"832");
        await Request(a,HttpMethod.Put,"collection/he1000se",204,first.Token);
        Assert.Empty((await Request(b,HttpMethod.Get,"collection",200))!.AsArray());
        Assert.Single((await Request(a,HttpMethod.Get,"collection",200))!.AsArray());
        await Request(a,HttpMethod.Delete,"collection/he1000se",204,first.Token);
        Assert.Empty((await Request(a,HttpMethod.Get,"collection",200))!.AsArray());
    }
}
