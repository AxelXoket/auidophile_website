using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Catalog.Tests;

public sealed class LoopbackTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<HttpRequestException?> Failure(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using var response = await send();
            return null;
        }
        catch (HttpRequestException error)
        {
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
                if (cause is OperationCanceledException or TimeoutException or
                    System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut })
                    throw;
            return error;
        }
    }

    private sealed class Probe : IAsyncDisposable
    {
        private readonly WebApplication app;
        private int connections;
        private int requests;
        public Uri Address => new(app.Urls.Single());
        public int Connections => Volatile.Read(ref connections);
        public int Requests => Volatile.Read(ref requests);

        public Probe(X509Certificate2? certificate = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Use(next => context =>
                {
                    Interlocked.Increment(ref connections);
                    return next(context);
                });
                if (certificate != null) listen.UseHttps(certificate);
            }));
            app = builder.Build();
            app.Run(http =>
            {
                Interlocked.Increment(ref requests);
                if (http.Request.Path == "/redirect") http.Response.Redirect("/unexpected");
                return Task.CompletedTask;
            });
        }

        public Task Start() => app.StartAsync(Cancel);
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    [Theory]
    [InlineData("http://127.0.0.1:0")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://localhost:5000")]
    [InlineData("http://fixture.invalid:5000")]
    [InlineData("http://fixture@127.0.0.1:5000")]
    [InlineData("http://127.0.0.1:5000/path")]
    [InlineData("http://127.0.0.1:5000/?q")]
    [InlineData("http://127.0.0.1:5000/#fragment")]
    [InlineData("https://127.0.0.1:5000")]
    public void RequiresALocalServerOrigin(string address)
    {
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var client = LoopbackClient.Create(new Uri(address));
        });
    }

    [Theory]
    [InlineData("port", false)]
    [InlineData("port", true)]
    [InlineData("http", false)]
    [InlineData("https", true)]
    [InlineData("credentials", false)]
    [InlineData("credentials", true)]
    public async Task DeniedDestinationsNeverReachAListener(string change, bool sync)
    {
        using var certificate = change == "http" ? AccountHost.Certificate() : null;
        await using var target = new Probe(certificate);
        await using var other = new Probe();
        await target.Start();
        await other.Start();
        using var client = LoopbackClient.Create(target.Address, certificate);
        using var warm = await client.GetAsync("ok", Cancel);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        Assert.Equal(1, target.Requests);
        var uri = new UriBuilder(target.Address);
        switch (change)
        {
            case "port": uri.Port = other.Address.Port; break;
            case "credentials": uri.UserName = "fixture"; break;
            default: uri.Scheme = change; break;
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, uri.Uri);
        var error = await Failure(() => sync
            ? Task.FromResult(client.Send(request, Cancel)) : client.SendAsync(request, Cancel));
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"active={target.Connections}/{target.Requests} other={other.Connections}/{other.Requests} error={error?.GetType().Name}");
        Assert.Equal((0, 0), (other.Connections, other.Requests));
        Assert.Equal((1, 1), (target.Connections, target.Requests));
        Assert.IsType<InvalidOperationException>(error?.InnerException);
        using var independent = LoopbackClient.Create(other.Address);
        using var control = await independent.GetAsync("ok", Cancel);
        Assert.Equal(HttpStatusCode.OK, control.StatusCode);
        Assert.Equal((1, 1), (other.Connections, other.Requests));
        using var valid = new HttpRequestMessage(HttpMethod.Get, "ok");
        using var next = sync ? client.Send(valid, Cancel) : await client.SendAsync(valid, Cancel);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(2, target.Requests);
    }

    [Fact]
    public async Task RedirectsStayAtTheFirstResponse()
    {
        await using var target = new Probe();
        await target.Start();
        using var client = LoopbackClient.Create(target.Address);
        using var reply = await client.GetAsync("/redirect", Cancel);
        Assert.Equal(HttpStatusCode.Found, reply.StatusCode);
        Assert.Equal("/unexpected", reply.Headers.Location?.OriginalString);
        Assert.Equal(1, target.Requests);
    }

    [Fact]
    public async Task WrongCertificateStopsBeforeHttp()
    {
        using var actual = AccountHost.Certificate();
        using var other = AccountHost.Certificate();
        await using var target = new Probe(actual);
        await target.Start();
        using var denied = LoopbackClient.Create(target.Address, other);
        var error = await Failure(() => denied.GetAsync("private", Cancel));
        Assert.NotNull(error);
        Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.Equal((1, 0), (target.Connections, target.Requests));
        using var client = LoopbackClient.Create(target.Address, actual);
        using var reply = await client.GetAsync("private", Cancel);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal((2, 1), (target.Connections, target.Requests));
    }
}
