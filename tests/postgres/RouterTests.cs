using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private sealed class RouterStub(string scenario) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post,request.Method);
            Assert.Equal("https://eu.openrouter.ai/api/v1/chat/completions",request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer fixture-token",request.Headers.Authorization?.ToString());
            var body=(await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
            Assert.Equal(new[] { "max_tokens","messages","model","provider","response_format","stream" },
                body.Select(p=>p.Key).Order(StringComparer.Ordinal));
            Assert.False((bool)body["stream"]!);
            Assert.Equal("sample/model",(string)body["model"]!);
            var gate=body["provider"]!;
            Assert.False((bool)gate["allow_fallbacks"]!);
            Assert.True((bool)gate["require_parameters"]!);
            Assert.True((bool)gate["zdr"]!);
            Assert.Equal("deny",(string)gate["data_collection"]!);
            Assert.Equal("fixture/region",(string)Assert.Single(gate["only"]!.AsArray())!);
            Assert.True((bool)body["response_format"]!["json_schema"]!["strict"]!);
            var messages=body["messages"]!.AsArray();
            Assert.Equal(2,messages.Count);
            Assert.DoesNotContain("private",messages.ToJsonString());
            Assert.DoesNotContain(FeedFixture.Id,messages.ToJsonString());
            Assert.DoesNotContain("Aurora",messages.ToJsonString());
            Assert.Equal("""[{"slot":0,"form":"over-ear"}]""",(string)messages[1]!["content"]!);
            var prices=Assert.IsType<JsonObject>(gate["max_price"]);
            Assert.Equal(0.02m,(decimal)prices["prompt"]!);
            Assert.Equal(0.125m,(decimal)prices["completion"]!);
            Assert.Equal(0m,(decimal)prices["request"]!);
            if (scenario=="lost") throw new HttpRequestException();
            string content=scenario switch
            {
                "unknown" => """{"slots":[1]}""",
                "duplicate" => """{"slots":[0,0]}""",
                "injection" => """{"slots":[0],"instruction":"ignored"}""",
                "malformed" => "{",
                _ => """{"slots":[0]}"""
            };
            var message=new JsonObject { ["role"]="assistant", ["content"]=content };
            if (scenario=="tool") message["tool_calls"]=new JsonArray("ignored");
            var result=new JsonObject
            {
                ["model"]=scenario=="model" ? "other/model" : "sample/model",
                ["provider"]=scenario=="provider" ? "Other" : "Fixture",
                ["choices"]=new JsonArray(new JsonObject
                {
                    ["message"]=message, ["finish_reason"]=scenario=="partial" ? "length" : "stop"
                }),
                ["usage"]=new JsonObject { ["cost"]=scenario=="over" ? 0.000101m : 0.0000115m }
            };
            if (scenario=="unpriced") result.Remove("usage");
            if (scenario=="error") result["error"]=new JsonObject();
            if (scenario=="large") result["unused"]=new string('a',70000);
            return new HttpResponseMessage(scenario=="down" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content=JsonContent.Create(result) };
        }
    }

    [Theory]
    [InlineData("valid",1,"Completed","Settled",12L)]
    [InlineData("base",0,"Failed","Released",0L)]
    [InlineData("prefix",0,"Failed","Released",0L)]
    [InlineData("ambiguous",0,"Failed","Released",0L)]
    [InlineData("unknown-endpoint",0,"Failed","Released",0L)]
    [InlineData("missing-budget",0,"Failed","Released",0L)]
    [InlineData("wrong-key",0,"Failed","Released",0L)]
    [InlineData("unbound-model",0,"Failed","Released",0L)]
    [InlineData("wrong-guardrail",0,"Failed","Released",0L)]
    [InlineData("byok",0,"Failed","Released",0L)]
    [InlineData("input-price",0,"Failed","Released",0L)]
    [InlineData("output-price",0,"Failed","Released",0L)]
    [InlineData("token-bound",0,"Failed","Released",0L)]
    [InlineData("curated",0,"Failed","Released",0L)]
    [InlineData("summary",0,"Failed","Released",0L)]
    [InlineData("transfer",0,"Failed","Released",0L)]
    [InlineData("ceiling",0,"Failed","Released",0L)]
    [InlineData("expired",0,"Failed","Released",0L)]
    [InlineData("region",0,"Failed","Released",0L)]
    [InlineData("policy",0,"Failed","Released",0L)]
    [InlineData("retention",0,"Failed","Released",0L)]
    [InlineData("schema",0,"Failed","Released",0L)]
    [InlineData("unpriced",1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("over",1,"Failed","ReconciliationRequired",null)]
    [InlineData("lost",1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("large",1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("unknown",1,"Failed","PartiallySettled",12L)]
    [InlineData("duplicate",1,"Failed","PartiallySettled",12L)]
    [InlineData("injection",1,"Failed","PartiallySettled",12L)]
    [InlineData("malformed",1,"Failed","PartiallySettled",12L)]
    [InlineData("model",1,"Failed","PartiallySettled",12L)]
    [InlineData("provider",1,"Failed","PartiallySettled",12L)]
    [InlineData("partial",1,"Failed","PartiallySettled",12L)]
    [InlineData("tool",1,"Failed","PartiallySettled",12L)]
    [InlineData("error",1,"Failed","PartiallySettled",12L)]
    [InlineData("down",1,"Failed","PartiallySettled",12L)]
    public async Task RegionalRequestsUseOneAuthorizedAttempt(string scenario,int calls,string outcome,
        string settlement,long? amount)
    {
        var db=await Published();
        await using var feeds=new RefreshDb(fixture,db);
        var mask=FeedRights|Usage.Transfer|Usage.Summarize;
        await feeds.Register("maker",true,rights:scenario=="transfer" ? mask & ~Usage.Transfer : mask);
        await feeds.Register("shop",false,rights:scenario=="summary" ? mask & ~Usage.Summarize : mask);
        await feeds.Import("maker",FeedFixture.List(FeedTime,null));
        await feeds.Import("shop",FeedFixture.List(FeedTime));
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"870");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch+"UPDATE billing.policy SET provider='openrouter';");
        var id=await Advice(client,auth.Token,new("Compare private@example.invalid",
            [scenario=="curated" ? Unit.Id : FeedFixture.Id]));
        var endpoint=scenario switch { "base"=>"fixture", "prefix"=>"fixture/turbo", _=>"fixture/region" };
        var controls=new RouterControls("sample/model",["fixture/region","fixture/turbo/eu","fixture/turbo/us"],
            "europe",true,Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fixture-token"u8)),
            100,4200,0.02m,0.125m);
        controls=scenario switch
        {
            "base" => controls with { Endpoints=[endpoint] },
            "prefix" => controls with { Endpoints=[endpoint,.. controls.Endpoints] },
            "ambiguous" => controls with { Endpoints=[endpoint,endpoint] },
            "unknown-endpoint" => controls with { Endpoints=["other/region"] },
            "missing-budget" => controls with { AccountLimitMicros=0 },
            "wrong-key" => controls with { KeySha256=new string('0',64) },
            "unbound-model" => controls with { Model="other/model" },
            "wrong-guardrail" => controls with { DataRegion="global" },
            "byok" => controls with { SharedOnly=false },
            "input-price" => controls with { PromptPerMillion=0 },
            "output-price" => controls with { CompletionPerMillion=0 },
            "token-bound" => controls with { PromptTokenBound=4201 },
            _ => controls
        };
        var gate=new RouterApproval(scenario=="region" ? "other" : "eu","sample/model",endpoint,
            "Fixture",scenario!="policy",scenario!="retention",scenario!="schema",
            scenario=="ceiling" ? 101 : 100,scenario=="expired" ? Now.AddHours(-1) : Now.AddHours(1),
            scenario=="ceiling" ? controls with { AccountLimitMicros=101 } : controls);
        var stub=new RouterStub(scenario);
        using var provider=new OpenRouterProvider(gate,"fixture-token",TimeProvider.System,stub);
        var connections = 0;
        var builder = new NpgsqlDataSourceBuilder(fixture.Connection(db, "test_intelligence"));
        builder.ConnectionStringBuilder.Pooling = true;
        builder.ConnectionStringBuilder.MaxPoolSize = 1;
        builder.UsePhysicalConnectionInitializer(_ => Interlocked.Increment(ref connections), _ =>
        {
            Interlocked.Increment(ref connections);
            return Task.CompletedTask;
        });
        await using var data = builder.Build();
        var worker=new ResearchWorker(data,provider);
        var task=await worker.Claim(Cancel);
        Assert.NotNull(task);
        Assert.Equal("processed",await worker.Execute(task with { CeilingMicros=1000 },Cancel));
        Assert.Equal("stale",await worker.Execute(task,Cancel));
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(calls,stub.Calls);
        Assert.Equal(1, connections);
        var state=await State(client,id,outcome,settlement);
        Assert.Equal(amount,(long?)state["cost"]!["spentMicros"]);
        Assert.Equal(calls==1,await Scalar(admin,"SELECT dispatched_at IS NOT NULL FROM billing.reservation"));
        if (outcome=="Completed")
            Assert.Equal(FeedFixture.Id,(string)Assert.Single(state["report"]!["choices"]!.AsArray())!["variantId"]!);
        else Assert.Null(state["report"]);
    }
}
