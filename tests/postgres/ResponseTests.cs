using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Catalog.PublicApi;
using Xunit;

namespace Catalog.Tests;

public sealed class ResponseTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    internal static void Headers(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff",Single("X-Content-Type-Options"));
        Assert.Equal("no-referrer",Single("Referrer-Policy"));
        var directives=Single("Content-Security-Policy").Split(';',StringSplitOptions.TrimEntries);
        Assert.Equal(new[]{"base-uri","default-src","form-action","frame-ancestors"},
            directives.Select(d=>d.Split(' ')[0]).Order(StringComparer.Ordinal));
        Assert.All(directives,d=>Assert.Equal("'none'",Assert.Single(d.Split(' ').Skip(1))));

        string Single(string header)
        {
            Assert.True(response.Headers.TryGetValues(header,out var values),header);
            return Assert.Single(values);
        }
    }

    [Theory]
    [InlineData("products",200)]
    [InlineData("invalid",422)]
    [InlineData("missing",404)]
    [InlineData("unavailable",503)]
    [InlineData("unexpected",500)]
    [InlineData("photo",200)]
    public async Task CatalogResponsesKeepTheirMediaType(string route,int status)
    {
        var photos=DemoServer.LoadPhotos();
        var original=photos["airpods-pro-3"];
        await using var app=route is "unavailable" or "unexpected" ? DemoServer.Build(0)
            : DemoServer.Create(0,TimeProvider.System,photos:photos);
        if (route=="unavailable") app.MapCatalog((_,_)=>throw new TimeoutException(),TimeProvider.System,()=>null);
        if (route=="unexpected") app.MapCatalog((_,_)=>throw new InvalidOperationException("fixture"),TimeProvider.System,()=>null);
        await app.StartAsync(Cancel);
        using var client=LoopbackClient.Create(new Uri(app.Urls.Single()));
        var path=route switch
        {
            "invalid"=>"products",
            "photo"=>original.Info.Url,
            "missing"=>original.Info.Url.Replace(original.Sha256,new string('0',64),StringComparison.Ordinal),
            _=>"products?lang=en&market=DE&shipTo=FR&currency=EUR"
        };
        using var response=await client.GetAsync(path,Cancel);
        Assert.Equal(status,(int)response.StatusCode);
        var bytes=await response.Content.ReadAsByteArrayAsync(Cancel);
        if(route=="photo")
        {
            Assert.Equal("image/jpeg",response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(original.Sha256,Convert.ToHexStringLower(SHA256.HashData(bytes)));
            var links=string.Join(", ",response.Headers.GetValues("Link"));
            Assert.Contains(original.Info.License,links);
            Assert.Contains(original.Info.Source,links);
        }
        else
        {
            Assert.False(response.Headers.Contains("Link"));
            Assert.Equal(status==200 ? "application/json":"application/problem+json",response.Content.Headers.ContentType?.MediaType);
            var body=JsonNode.Parse(bytes)!;
            Assert.DoesNotContain("fixture",body.ToJsonString());
            if(status==200) Assert.NotEmpty(body["data"]!.AsArray());
            else Assert.Equal(status,(int)body["status"]!);
        }
        Headers(response);
    }

    [Theory]
    [InlineData("session",200)]
    [InlineData("guest",401)]
    [InlineData("origin",400)]
    [InlineData("csrf",403)]
    [InlineData("unexpected",500)]
    public async Task AccountResponsesKeepTheirAccessRules(string route,int status)
    {
        await using var app=new AccountHost("Host=127.0.0.1;Port=1;Pooling=false",configure: services =>
        {
            if(route=="unexpected")
                services.AddScoped<IAntiforgery>(_=>throw new InvalidOperationException("fixture"));
        },googleEnabled:false);
        using var client=await app.Client();
        if(route=="origin") client.DefaultRequestHeaders.Host="example.invalid";
        using var response=route=="csrf" ? await client.PostAsync("/auth/login",null,Cancel)
            : await client.GetAsync(route is "session" or "unexpected" ? "/auth/session":"me",Cancel);
        Assert.Equal(status,(int)response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(status==200 ? "application/json":"application/problem+json",response.Content.Headers.ContentType?.MediaType);
        var doc=JsonNode.Parse(await response.Content.ReadAsByteArrayAsync(Cancel))!;
        Assert.DoesNotContain("fixture",doc.ToJsonString());
        if(status==200)
        {
            Assert.False(string.IsNullOrEmpty((string?)doc["csrfToken"]));
            Assert.Contains("secure",Assert.Single(response.Headers.GetValues("Set-Cookie")),StringComparison.OrdinalIgnoreCase);
        }
        else Assert.Equal(status,(int)doc["status"]!);
        Headers(response);
    }

    [Fact]
    public async Task FailureAfterTheFirstBytesDoesNotWriteAnotherBody()
    {
        await using var app=DemoServer.Create(0,TimeProvider.System);
        var delivered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/partial",async (HttpContext http)=>
        {
            http.Response.ContentType="text/event-stream";
            await http.Response.WriteAsync("ok",http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(4),http.RequestAborted);
            throw new InvalidOperationException("fixture");
        });
        await app.StartAsync(Cancel);
        using var client=LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var response=await client.GetAsync("/partial",HttpCompletionOption.ResponseHeadersRead,Cancel);
        Assert.Equal(200,(int)response.StatusCode);
        Headers(response);
        await using var stream=await response.Content.ReadAsStreamAsync(Cancel);
        var prefix=new byte[2];
        await stream.ReadExactlyAsync(prefix,Cancel);
        Assert.Equal("ok"u8.ToArray(),prefix);
        delivered.SetResult();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            var count = await stream.ReadAsync(prefix, limit.Token);
            Assert.Fail($"Unexpected stream completion with {count} extra bytes.");
        });
    }

    [Theory]
    [InlineData("head",405)]
    [InlineData("conditional",200)]
    [InlineData("unchanged",304)]
    public async Task MediaOnlyReturnsBytesForTheApprovedGet(string request,int status)
    {
        var photos=DemoServer.LoadPhotos();
        var photo=photos["airpods-pro-3"];
        await using var app=DemoServer.Create(0,TimeProvider.System,photos:photos);
        // The catalog has no validator. Exercise 304 separately through the same response pipeline.
        app.MapGet("/unchanged",()=>Results.StatusCode(304));
        await app.StartAsync(Cancel);
        using var client=LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var message=new HttpRequestMessage(request=="head" ? HttpMethod.Head : HttpMethod.Get,
            request=="unchanged" ? "/unchanged":photo.Info.Url);
        if(request=="conditional") message.Headers.IfNoneMatch.ParseAdd("\"previous\"");
        using var response=await client.SendAsync(message,Cancel);
        var bytes=await response.Content.ReadAsByteArrayAsync(Cancel);
        Assert.Equal(status,(int)response.StatusCode);
        Headers(response);
        if(request=="conditional")
        {
            Assert.Equal(photo.Sha256,Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal("image/jpeg",response.Content.Headers.ContentType?.MediaType);
        }
        else
        {
            Assert.Empty(bytes);
            Assert.False(response.Headers.Contains("Link"));
        }
    }
}
