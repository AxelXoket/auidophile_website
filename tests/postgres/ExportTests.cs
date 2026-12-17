using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<JsonNode?> ExportPage(HttpClient client, string? csrf, string section, int status,
        string? after = null, string? raw = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "export");
        if (csrf != null) request.Headers.Add("X-CSRF-Token",csrf);
        request.Content = raw == null ? JsonContent.Create(new { section, after })
            : new StringContent(raw,Encoding.UTF8,"application/json");
        using var response = await client.SendAsync(request,Cancel);
        Assert.Equal(status,(int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (status != 200)
        {
            Assert.Null(response.Content.Headers.ContentDisposition);
            Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
            return null;
        }
        AssertExportAttachment(response);
        var page = await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        Assert.Equal(section,(string)page!["section"]!);
        Assert.Equal(1,(int)page["version"]!);
        Assert.InRange(page["items"]!.AsArray().Count,0,25);
        Assert.Equal(4,page.AsObject().Count);
        return page;
    }

    [Theory]
    [InlineData("guest",401)]
    [InlineData("csrf",403)]
    [InlineData("blank",403)]
    [InlineData("future",403)]
    [InlineData("old",403)]
    [InlineData("recent",200)]
    [InlineData("other",422)]
    [InlineData("unexpected",422)]
    [InlineData("duplicate",422)]
    [InlineData("cursor",422)]
    [InlineData("malformed",422)]
    [InlineData("invalid",422)]
    [InlineData("upper",422)]
    [InlineData("compact",422)]
    [InlineData("zero",422)]
    public async Task PrivateExportsRequireAFreshSessionForEveryPage(string scenario,int code)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        if (scenario=="guest")
        {
            await ExportPage(client,null,"profile",code);
            return;
        }
        var auth=await SignIn(host,client,"861");
        await using var admin=await fixture.Connect(db);
        string? stamp=scenario switch
        {
            "old"=>"clock_timestamp()-interval '5 minutes'",
            "blank"=>"NULL",
            "future"=>"clock_timestamp()+interval '1 minute'",
            "recent"=>"clock_timestamp()-interval '4 minutes 30 seconds'",
            _=>null
        };
        if (stamp!=null) await Execute(admin,$"UPDATE accounts.session SET issued_at={stamp}");
        string? raw=scenario switch
        {
            "unexpected"=>"""{"section":"profile","accountId":"other"}""",
            "duplicate"=>"""{"section":"profile","section":"watches"}""",
            "malformed"=>"{",
            _=>null
        };
        var section=scenario switch { "other"=>"other", "invalid" or "upper"=>"requests", "compact"=>"watches", "zero"=>"collection", _=>"profile" };
        var cursor=scenario switch
        {
            "cursor" or "invalid"=>"bad",
            "upper"=>"AB000000-0000-0000-0000-000000000000",
            "compact"=>"ab000000000000000000000000000000",
            "zero"=>"prefix\0suffix",
            _=>null
        };
        var page=await ExportPage(client,scenario=="csrf" ? null : auth.Token,section,code,
            cursor,raw);
        if (code!=200) return;
        var profile=Assert.Single(page!["items"]!.AsArray())!;
        Assert.Equal(3,profile.AsObject().Count);
        Assert.Equal("google",(string)profile["signIn"]!);
        Assert.False((bool)profile["authenticator"]!);
        Assert.Equal("free",(string)profile["membership"]!["plan"]!);
        Assert.Null(page["next"]);
    }

    [Theory]
    [InlineData("collection",25)]
    [InlineData("collection",26)]
    [InlineData("requests",25)]
    [InlineData("requests",26)]
    [InlineData("watches",25)]
    [InlineData("watches",26)]
    public async Task ExportPagesShowOnlyTheCurrentAccountsInputs(string section,int count)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var login=await SignIn(host,a,"862");
        await using var admin=await fixture.Connect(db);
        var account=(Guid)(await Scalar(admin,"SELECT id FROM accounts.member"))!;
        var peer=await SignIn(host,b,"863");
        var other=(Guid)(await Scalar(admin,$"SELECT id FROM accounts.member WHERE id<>'{account}'"))!;
        async Task SeedExport(Guid member,int size,string prefix)
        {
            var sql=section switch
            {
                "collection"=>$"""
                    INSERT INTO accounts.collection(account_id,variant_id)
                    SELECT '{member}', '{prefix}'||lpad(n::text,2,'0') FROM generate_series(1,{size}) n
                    """,
                "watches"=>$$"""
                    INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic,match_key)
                    SELECT '{{member}}','{{prefix}}'||n,sha256('identity'),'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}',
                        'restock',sha256('hidden') FROM generate_series(1,{{size}}) n
                    """,
                _=>$$"""
                    INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at,state,report)
                    SELECT '{{member}}','research',sha256(n::text::bytea),sha256('private'),
                        jsonb_build_object('variantIds',jsonb_build_array('{{prefix}}'||n),'topics','["bass"]'::jsonb,
                            'lang','en','preferences','[{"field":"weight","importance":"prefer","maximumGrams":300,"private":"hidden"}]'::jsonb,
                            'destination','{"market":"DE","shipTo":"FR","currency":"EUR","extra":"hidden"}'::jsonb,
                            'question','hidden','identityProof',1),
                        'local',now(),'Completed','{"text":"hidden"}' FROM generate_series(1,{{size}}) n
                    """
            };
            await Execute(admin,sql);
        }
        await SeedExport(account,count,"selected-");
        await SeedExport(other,26,"different-");
        var page=await ExportPage(a,login.Token,section,200);
        var items=page!["items"]!.AsArray();
        Assert.Equal(25,items.Count);
        string? after=(string?)page["next"];
        Assert.Equal(count==25 ? null : (string)items[24]!["id"]!,after);
        var peerPage=await ExportPage(b,peer.Token,section,200);
        Assert.DoesNotContain("selected-",peerPage!.ToJsonString());
        await ExportPage(a,login.Token,section,409,(string)peerPage["next"]!);
        var rows=items.Select(x=>x!).ToList();
        if (after!=null)
        {
            var next=await ExportPage(a,login.Token,section,200,after);
            rows.Add(Assert.Single(next!["items"]!.AsArray())!);
            Assert.Null(next["next"]);
            await Execute(admin,$"UPDATE accounts.session SET issued_at=now()-interval '6 minutes' WHERE account_id='{account}'");
            using var fresh=await host.Client();
            var signIn=await SignIn(host,fresh,"862");
            await ExportPage(a,login.Token,section,403,after);
            await ExportPage(fresh,signIn.Token,section,200,after);
            var deletion=section switch
            {
                "collection"=>$"DELETE FROM accounts.collection WHERE account_id='{account}' AND variant_id='{after}'",
                "watches"=>$"DELETE FROM alerts.watch WHERE member_id='{account}' AND id='{after}'",
                _=>$"DELETE FROM research.job WHERE member_id='{account}' AND id='{after}'"
            };
            await Execute(admin,deletion);
            await ExportPage(fresh,signIn.Token,section,409,after);
        }
        Assert.Equal(count,rows.Select(x=>(string)x["id"]!).Distinct().Count());
        foreach (var row in rows)
        {
            var text=row.ToJsonString();
            Assert.Contains("selected-",text);
            Assert.DoesNotContain("different-",text);
            Assert.DoesNotContain("hidden",text);
            Assert.DoesNotContain(account.ToString(),text);
            Assert.DoesNotContain("identityProof",text);
            if (section=="collection") Assert.Single(row.AsObject());
            else Assert.Equal("FR",(string)row["destination"]!["shipTo"]!);
            if (section=="requests") Assert.Equal(300,(int)row["preferences"]![0]!["maximumGrams"]!);
        }
    }

    [Theory]
    [InlineData("topics")]
    [InlineData("variantIds")]
    [InlineData("lang")]
    [InlineData("maximum")]
    [InlineData("weight")]
    [InlineData("field")]
    [InlineData("importance")]
    [InlineData("value")]
    [InlineData("market")]
    [InlineData("shipTo")]
    [InlineData("currency")]
    public async Task ExportRejectsNestedValuesInListeningInputs(string field)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"864");
        await using var admin=await fixture.Connect(db);
        var intent=JsonNode.Parse("""
            {"variantIds":["example"],"topics":["bass"],"lang":"en","maximum":200,
             "destination":{"market":"DE","shipTo":"FR","currency":"EUR"},
             "preferences":[{"field":"weight","importance":"prefer","maximumGrams":300}]}
            """)!;
        var unexpected=new JsonObject { ["private"]="hidden" };
        if (field is "variantIds" or "topics") intent[field]![0]=unexpected;
        else if (field is "market" or "shipTo" or "currency") intent["destination"]![field]=unexpected;
        else if (field is "weight" or "field" or "importance" or "value")
            intent["preferences"]![0]![field=="weight" ? "maximumGrams" : field]=unexpected;
        else intent[field]=unexpected;
        await using var insert=new NpgsqlCommand("""
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider)
            SELECT id,'assistant',sha256('input'),sha256('private'),$1::jsonb,'local' FROM accounts.member
            """,admin);
        insert.Parameters.AddWithValue(intent.ToJsonString());
        Assert.Equal(1,await insert.ExecuteNonQueryAsync(Cancel));
        using var request=new HttpRequestMessage(HttpMethod.Post,"export");
        request.Headers.Add("X-CSRF-Token",login.Token);
        request.Content=JsonContent.Create(new {section="requests"});
        using var result=await client.SendAsync(request,Cancel);
        var payload=await result.Content.ReadAsStringAsync(Cancel);
        Assert.DoesNotContain("hidden",payload);
        Assert.Equal(503,(int)result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        Assert.Null(result.Content.Headers.ContentDisposition);
    }

    [Fact]
    public async Task PrivateProfileDescribesAccessWithoutExportingSecrets()
    {
        var db=await Published();
        using var provider=new LocalAccess();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"),3,provider.Configure);
        using var user=await host.Client();
        await Signup(user,provider);
        await RefreshToken(user);
        using var login=await Post(user,"/auth/login",new {identifier="listener",password=Pass},204);
        await RefreshToken(user);
        using var setup=await Post(user,"authenticator/setup",new {},200);
        var body=(await setup.Content.ReadFromJsonAsync<JsonNode>(Cancel))!;
        var code=Code((string)body["uri"]!,provider.Clock.Now);
        using var confirmation=await Post(user,"authenticator/confirm",new {code,enrollment=(string)body["enrollment"]!},200);
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        Assert.Equal(204,await Scalar(admin,$"""
            SELECT membership.apply_event(gen_random_uuid(),sha256('fixture'),'{reference}',1,'paid','yearly',
                date_trunc('second',now())+interval '365 days',date_trunc('second',now()))
            """));
        var result=await ExportPage(user,null,"profile",200);
        var profile=Assert.Single(result!["items"]!.AsArray())!;
        Assert.Equal(3,profile.AsObject().Count);
        Assert.Equal("password",(string)profile["signIn"]!);
        Assert.True((bool)profile["authenticator"]!);
        var plan=profile["membership"]!;
        Assert.Equal(4,plan.AsObject().Count);
        Assert.Equal("premium",(string)plan["plan"]!);
        Assert.Equal("paid",(string)plan["state"]!);
        Assert.Equal("yearly",(string)plan["cadence"]!);
        var expiry=(DateTime)(await Scalar(admin,"SELECT premium_until FROM accounts.member"))!;
        Assert.Equal(new DateTimeOffset(expiry),(DateTimeOffset)plan["paidUntil"]!);
        Assert.DoesNotContain(reference.ToString(),result.ToJsonString());
    }

    [Fact]
    public async Task ExportUsesOnlyTheTokenFromTheCurrentAccountOnAReusedConnection()
    {
        var db=await Published();
        await using var admin=await fixture.Connect(db);
        await Execute(admin,"""
            SELECT accounts.sign_in(sha256('a'),sha256('first'));
            SELECT accounts.sign_in(sha256('b'),sha256('second'));
            UPDATE accounts.session SET issued_at=clock_timestamp();
            INSERT INTO accounts.collection(account_id,variant_id)
                SELECT account_id,'saved' FROM accounts.session WHERE digest=sha256('first')
            """);
        var builder=new NpgsqlConnectionStringBuilder(fixture.Connection(db,"test_account")) {Pooling=true,MaxPoolSize=1};
        await using var pool=NpgsqlDataSource.Create(builder.ConnectionString);
        const string page="SELECT document->'items' FROM accounts.export_page(sha256('first'),'collection',NULL)";
        int pid;
        await using (var first=await pool.OpenConnectionAsync(Cancel))
        {
            pid=first.ProcessID;
            await using var tx=await first.BeginTransactionAsync(Cancel);
            Assert.Equal(false,await Scalar(first,"SELECT accounts.enter_session(sha256('first'))"));
            Assert.Contains("saved",(string)(await Scalar(first,page))!);
            await tx.CommitAsync(Cancel);
        }
        await using var second=await pool.OpenConnectionAsync(Cancel);
        Assert.Equal(pid,second.ProcessID);
        Assert.Equal(DBNull.Value,await Scalar(second,page));
        await using var again=await second.BeginTransactionAsync(Cancel);
        Assert.Equal(false,await Scalar(second,"SELECT accounts.enter_session(sha256('second'))"));
        Assert.Equal(DBNull.Value,await Scalar(second,page));
        Assert.Equal(403,await Scalar(second,"SELECT code FROM accounts.export_page(sha256('first'),'collection',NULL)"));
        Assert.Equal("[]",await Scalar(second,"SELECT document->'items' FROM accounts.export_page(sha256('second'),'collection',NULL)"));
    }

    [Theory]
    [InlineData("test_membership")]
    [InlineData("test_reader")]
    [InlineData("test_intelligence")]
    [InlineData("test_billing")]
    [InlineData("test_alerts")]
    public async Task PrivateExportRequiresTheAccountRole(string role)
    {
        var db=await Published();
        await using var login=await fixture.Connect(db,role);
        await Denied("42501",()=>Scalar(login,"SELECT code FROM accounts.export_page(sha256('token'),'profile',NULL)"));
    }

    [Theory]
    [InlineData("Market")]
    [InlineData("ShipTo")]
    [InlineData("Currency")]
    public async Task ExportRejectsNestedWatchDestinations(string field)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"865");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,$$"""
            INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic)
            SELECT id,'example',sha256('key'),'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}'::jsonb
                || jsonb_build_object('{{field}}',jsonb_build_object('private','hidden')),'restock'
            FROM accounts.member
            """);
        await ExportPage(client,login.Token,"watches",503);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateExportRechecksTimeAfterReadingThePage(bool sessionEnds)
    {
        var db=await Published();
        await using var monitor=await fixture.Connect(db);
        await using var blocker=await fixture.Connect(db);
        await using var reader=await fixture.Connect(db,"test_account");
        await Execute(monitor,"SELECT accounts.sign_in(sha256('s'),sha256('page'))");
        await using var hold=await blocker.BeginTransactionAsync(Cancel);
        await Execute(blocker,"LOCK TABLE alerts.watch IN ACCESS EXCLUSIVE MODE");
        var deadline=(DateTime)(await Scalar(monitor,sessionEnds
            ? "UPDATE accounts.session SET issued_at=clock_timestamp(),expires_at=clock_timestamp()+interval '3 seconds' RETURNING expires_at"
            : "UPDATE accounts.session SET issued_at=clock_timestamp()-interval '297 seconds' RETURNING issued_at+interval '5 minutes'"))!;
        await using var reading=await reader.BeginTransactionAsync(Cancel);
        Assert.Equal(false,await Scalar(reader,"SELECT accounts.enter_session(sha256('page'))"));
        var result=Scalar(reader,"SELECT code FROM accounts.export_page(sha256('page'),'watches',NULL)");
        await WaitForBlock(monitor,blocker,reader);
        await using var wait=new NpgsqlCommand("SELECT pg_sleep(greatest(0,extract(epoch FROM $1::timestamptz-clock_timestamp())+0.1))",monitor);
        wait.Parameters.AddWithValue(deadline);
        Assert.True((DateTime)(await Scalar(monitor,"SELECT clock_timestamp()"))!<deadline);
        await wait.ExecuteNonQueryAsync(Cancel);
        await hold.CommitAsync(Cancel);
        Assert.Equal(403,await result);
    }

    [Theory]
    [InlineData("language",503)]
    [InlineData("topic",503)]
    [InlineData("free-text",503)]
    [InlineData("form",503)]
    [InlineData("driver",503)]
    [InlineData("enclosure",503)]
    [InlineData("duplicate",503)]
    [InlineData("negative",503)]
    [InlineData("zero",503)]
    [InlineData("over-budget-limit",503)]
    [InlineData("no-destination",503)]
    [InlineData("price-limit",200)]
    [InlineData("duplicate-id",503)]
    [InlineData("duplicate-field",503)]
    [InlineData("five",200)]
    [InlineData("six",503)]
    [InlineData("id-limit",200)]
    [InlineData("oversized",503)]
    [InlineData("bad-id",503)]
    [InlineData("unknown",503)]
    [InlineData("ignore",200)]
    [InlineData("legacy",200)]
    [InlineData("valid",200)]
    public async Task PrivateExportUsesTheListeningVocabularyForEarlierJobs(string field,int status)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"866");
        await using var admin=await fixture.Connect(db);
        var intent=JsonNode.Parse("""
            {"variantIds":["ear-1"],"topics":["bass"],"lang":"tr",
             "preferences":[{"field":"bass","importance":"prefer","value":"commute"}]}
            """)!;
        if (field=="legacy") intent.AsObject().Remove("preferences");
        if (field=="language") intent["lang"]="hidden";
        if (field=="topic") intent["topics"]![0]="hidden";
        if (field=="free-text") intent["preferences"]![0]!["value"]="hidden phrase";
        if (field is "form" or "driver" or "enclosure" or "unknown")
        {
            intent["preferences"]![0]!["field"]=field;
            intent["preferences"]![0]!["value"]="fixture-text";
        }
        if (field is "negative" or "zero" or "price-limit" or "over-budget-limit")
        {
            intent["destination"]=JsonNode.Parse("""{"market":"DE","shipTo":"FR","currency":"EUR"}""");
            intent["maximum"]=field switch
            {
                "negative"=>-1, "zero"=>0, "price-limit"=>100000000, _=>100000001
            };
        }
        if (field=="no-destination") intent["maximum"]=1;
        if (field=="duplicate-id") intent["variantIds"]!.AsArray().Add("ear-1");
        if (field=="duplicate-field") intent["preferences"]!.AsArray().Add(intent["preferences"]![0]!.DeepClone());
        if (field is "five" or "six")
            intent["variantIds"]=JsonContentIds(field=="five" ? 5 : 6);
        if (field=="id-limit") intent["variantIds"]![0]=new string('a',128);
        if (field=="duplicate") intent["topics"]!.AsArray().Add("bass");
        if (field=="oversized") intent["variantIds"]![0]=new string('a',129);
        if (field=="bad-id") intent["variantIds"]![0]="fixture text";
        if (field=="ignore")
        {
            intent["preferences"]![0]!["importance"]="ignore";
            intent["preferences"]![0]!.AsObject().Remove("value");
        }
        await using var insert=new NpgsqlCommand("""
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider)
            SELECT id,'assistant',sha256('input'),sha256('private'),$1::jsonb,'local' FROM accounts.member
            """,admin);
        insert.Parameters.AddWithValue(intent.ToJsonString());
        Assert.Equal(1,await insert.ExecuteNonQueryAsync(Cancel));
        var page=await CheckHistoricalExport(db,admin,client,login.Token,"requests",status);
        if (status!=200) return;
        var item=Assert.Single(page!["items"]!.AsArray())!;
        Assert.True(JsonNode.DeepEquals(intent["variantIds"],item["variantIds"]));
        Assert.True(JsonNode.DeepEquals(intent["maximum"],item["maximum"]));
        Assert.Equal("tr",(string)item["lang"]!);
        Assert.Equal("bass",(string)item["topics"]![0]!);
        if (field=="legacy") Assert.Empty(item["preferences"]!.AsArray());
        else if (field=="ignore") Assert.Equal("ignore",(string)item["preferences"]![0]!["importance"]!);
        else Assert.Equal("commute",(string)item["preferences"]![0]!["value"]!);
    }

    private async Task<JsonNode?> CheckHistoricalExport(string db,NpgsqlConnection admin,HttpClient client,
        string csrf,string section,int status)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"export");
        request.Headers.Add("X-CSRF-Token",csrf);
        request.Content=JsonContent.Create(new {section});
        using var response=await client.SendAsync(request,Cancel);
        var payload=await response.Content.ReadAsStringAsync(Cancel);
        await using var account=await fixture.Connect(db,"test_account");
        await using var tx=await account.BeginTransactionAsync(Cancel);
        var token=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1)",account);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(false,await enter.ExecuteScalarAsync(Cancel));
        await using var export=new NpgsqlCommand("SELECT code,document::text FROM accounts.export_page($1,$2,NULL)",account);
        export.Parameters.AddWithValue(token);
        export.Parameters.AddWithValue(section);
        await using var row=await export.ExecuteReaderAsync(Cancel);
        Assert.True(await row.ReadAsync(Cancel));
        Assert.Equal((status,status),(row.GetInt32(0),(int)response.StatusCode));
        Assert.Equal(status==503,row.IsDBNull(1));
        Assert.DoesNotContain("fixture-text",payload);
        Assert.DoesNotContain("hidden",payload);
        if (status==503)
        {
            Assert.Null(response.Content.Headers.ContentDisposition);
            Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
            Assert.Null(JsonNode.Parse(payload)!["items"]);
            return null;
        }
        AssertExportAttachment(response);
        var page=JsonNode.Parse(payload);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(row.GetString(1)),page));
        return page;
    }

    [Theory]
    [InlineData("collection","long",503)]
    [InlineData("collection","empty",503)]
    [InlineData("collection","control",503)]
    [InlineData("collection","limit",200)]
    [InlineData("watches","long",503)]
    [InlineData("watches","empty",503)]
    [InlineData("watches","control",503)]
    [InlineData("watches","seller",503)]
    [InlineData("watches","long-seller",503)]
    [InlineData("watches","alternative",503)]
    [InlineData("watches","empty-alternative",503)]
    [InlineData("watches","control-alternative",503)]
    [InlineData("watches","limit",200)]
    public async Task PrivateExportsValidateEarlierSavedProducts(string section,string field,int status)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"868");
        await using var admin=await fixture.Connect(db);
        string value=field switch
        {
            "long"=>new string('x',129), "empty"=>"", "control"=>"hidden\n", _=>new string('x',128)
        };
        var statement=section=="collection" ? "INSERT INTO accounts.collection SELECT id,$1 FROM accounts.member"
            : """
              INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic,seller,alternative)
              SELECT id,$1,sha256('key'),'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}','alternative',$2,$3
              FROM accounts.member
              """;
        await using var seed=new NpgsqlCommand(statement,admin);
        seed.Parameters.AddWithValue(value);
        if (section=="watches")
        {
            seed.Parameters.AddWithValue(field switch
            {
                "seller"=>"fixture text", "long-seller"=>new string('s',129), _=>"shop._-"+new string('s',121)
            });
            seed.Parameters.AddWithValue(field switch
            {
                "alternative"=>new string('y',129), "empty-alternative"=>"", "control-alternative"=>"hidden\t",
                _=>new string('y',128)
            });
        }
        Assert.Equal(1,await seed.ExecuteNonQueryAsync(Cancel));
        var page=await CheckHistoricalExport(db,admin,client,login.Token,section,status);
        if (status!=200) return;
        var item=Assert.Single(page!["items"]!.AsArray())!;
        Assert.Equal(value,(string)item[section=="collection" ? "id" : "variantId"]!);
        if (section=="watches")
        {
            Assert.Equal(seed.Parameters[1].Value,(string)item["seller"]!);
            Assert.Equal(seed.Parameters[2].Value,(string)item["alternative"]!);
        }
    }

    [Theory]
    [InlineData("collection")]
    [InlineData("watches")]
    [InlineData("requests")]
    public async Task PrivateExportNeverFillsAnEmptyPageWithAnotherAccountsInputs(string section)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var first=await SignIn(host,a,"867");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,"""
            INSERT INTO accounts.collection(account_id,variant_id) SELECT id,'sample' FROM accounts.member;
            INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic)
                SELECT id,'sample',sha256('sample'),'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}','restock' FROM accounts.member;
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider)
                SELECT id,'research',sha256('sample'),sha256('private'),
                    '{"variantIds":["sample"],"lang":"en","topics":["weight"]}','local' FROM accounts.member
            """);
        var filled=await ExportPage(a,first.Token,section,200);
        Assert.Single(filled!["items"]!.AsArray());
        var second=await SignIn(host,b,"868");
        var empty=await ExportPage(b,second.Token,section,200);
        Assert.Empty(empty!["items"]!.AsArray());
        Assert.Null(empty["next"]);
    }

    private static JsonArray JsonContentIds(int count) =>
        new(Enumerable.Range(1,count).Select(n=>(JsonNode)$"ear-{n}").ToArray());

    [Theory]
    [InlineData("query",422)]
    [InlineData("media",415)]
    [InlineData("null",422)]
    [InlineData("json",200)]
    public async Task PrivateExportUsesOnlyTheJsonBody(string scenario,int expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"867");
        using var request=new HttpRequestMessage(HttpMethod.Post,scenario=="query" ? "export?section=profile" : "export");
        request.Headers.Add("X-CSRF-Token",auth.Token);
        request.Content=new StringContent(scenario=="null" ? "null" : """{"section":"profile"}""",
            Encoding.UTF8,scenario=="media" ? "text/plain" : "application/json");
        using var response=await client.SendAsync(request,Cancel);
        Assert.Equal(expected,(int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (expected==200) AssertExportAttachment(response);
        else
        {
            Assert.Null(response.Content.Headers.ContentDisposition);
            Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Theory]
    [InlineData("-infinity",503)]
    [InlineData("infinity",503)]
    [InlineData("0001-01-01 00:00:00+00 BC",503)]
    [InlineData("0001-01-01 00:00:00+00",200)]
    [InlineData("9999-12-31 23:59:59.999999+00",200)]
    [InlineData("10000-01-01 00:00:00+00",503)]
    public async Task EarlierResearchDatesMatchTheExportContract(string stamp,int status)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"870");
        await using var admin=await fixture.Connect(db);
        await using var insert=new NpgsqlCommand("""
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at)
            SELECT id,'assistant',sha256('input'),sha256('private'),
                '{"variantIds":[],"topics":[],"lang":"en"}','local',$1::timestamptz FROM accounts.member
            """,admin);
        insert.Parameters.AddWithValue(stamp);
        Assert.Equal(1,await insert.ExecuteNonQueryAsync(Cancel));
        var page=await CheckHistoricalExport(db,admin,client,login.Token,"requests",status);
        if (status==200)
        {
            var item=Assert.Single(page!["items"]!.AsArray())!;
            Assert.Equal(TimeSpan.Zero,item["createdAt"]!.GetValue<DateTimeOffset>().Offset);
        }
    }

    [Fact]
    public async Task InvalidEarlierPeriodCannotCreateAProfileAttachment()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var login=await SignIn(host,client,"871");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,"UPDATE accounts.member SET premium_until='infinity'");
        await ExportPage(client,login.Token,"profile",503);
    }

    private static void AssertExportAttachment(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        var header=response.Content.Headers.ContentDisposition;
        Assert.Equal("attachment",header?.DispositionType);
        Assert.Equal("account.json",header?.FileName);
        Assert.Equal("application/json",response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ValidButUnknownCollectionCursorRequiresARestart()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var login=await SignIn(host,a,"872");
        await ExportPage(a,login.Token,"collection",409,"prefix\u0001suffix");
    }

    [Theory]
    [InlineData("collection")]
    [InlineData("watches")]
    [InlineData("requests")]
    public async Task NewEntriesOnBothSidesOfTheCursorDoNotRepeatEarlierPages(string section)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var login=await SignIn(host,a,"873");
        await using var admin=await fixture.Connect(db);
        // Earlier and later requests deliberately use IDs in reverse order.
        string Key(int id) => section=="collection" ? $"sample-{id:D3}" : $"00000000-0000-4000-8000-{id:D12}";
        async Task Insert(IEnumerable<(int Id,int Position)> rows)
        {
            var values=string.Join(",",rows.Select(row=>$"('{Key(row.Id)}',{row.Position})"));
            var input=$"FROM accounts.member m CROSS JOIN (VALUES {values}) v(key,position)";
            var sql=section switch
            {
                "collection"=>$"INSERT INTO accounts.collection(account_id,variant_id) SELECT m.id,v.key {input}",
                "watches"=>$$"""
                    INSERT INTO alerts.watch(id,member_id,variant_id,identity_key,destination,topic,match_key)
                    SELECT v.key::uuid,m.id,'sample-'||v.position,sha256('identity'),
                        '{"Market":"DE","ShipTo":"FR","Currency":"EUR"}','restock',sha256('hidden') {{input}}
                    """,
                _=>$$"""
                    INSERT INTO research.job(id,member_id,operation,request_key,fingerprint,intent,provider,created_at)
                    SELECT v.key::uuid,m.id,'research',sha256(v.key::bytea),sha256('private'),
                        '{"variantIds":["sample"],"topics":["bass"],"lang":"en"}','local',
                        timestamptz '2026-01-01 00:00:00+00'+v.position*interval '1 second' {{input}}
                    """
            };
            await Execute(admin,sql);
        }

        await Insert(Enumerable.Range(1,26).Select(n=>(n*2,n*2)));
        var first=await ExportPage(a,login.Token,section,200);
        var cursor=(string)first!["next"]!;
        Assert.Equal(Key(50),cursor);
        var ids=first["items"]!.AsArray().Select(i=>(string)i!["id"]!).ToArray();
        Assert.Equal(Enumerable.Range(1,25).Select(n=>Key(n*2)),ids);

        var earlier=section=="requests" ? 51 : 49;
        var later=section=="requests" ? 49 : 51;
        await Insert([(earlier,49),(later,51)]);
        var next=await ExportPage(a,login.Token,section,200,cursor);
        var tail=next!["items"]!.AsArray().Select(i=>(string)i!["id"]!).ToArray();
        Assert.Equal(new[]{Key(later),Key(52)},tail);
        Assert.Null(next["next"]);
        Assert.Empty(ids.Intersect(tail));
    }
}
