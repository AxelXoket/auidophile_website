using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

public static class LoopbackClient
{
    private static InvalidOperationException Blocked() => new("Blocked test destination.");

    public static HttpClient Create(Uri server, X509Certificate2? certificate = null)
    {
        if (!server.IsAbsoluteUri || server.Host != "127.0.0.1" ||
            server.Scheme != (certificate is null ? "http" : "https") ||
            server.IsDefaultPort || server.Port == 0 || server.UserInfo.Length != 0 ||
            server.PathAndQuery != "/" || server.Fragment.Length != 0)
            throw new InvalidOperationException("Only the test server is allowed.");

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, token) =>
            {
                var target = context.DnsEndPoint;
                if (target.Host != server.Host || target.Port != server.Port)
                    throw Blocked();

                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, server.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        if (certificate is not null)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, _) =>
                peer is not null && certificate.Equals(peer);
        return new(new Origin(server, handler))
            { BaseAddress = new(server, "/api/v1/"), Timeout = TimeSpan.FromSeconds(5) };
    }

    // A pooled connection does not run ConnectCallback for each request.
    private sealed class Origin(Uri server, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        private HttpRequestMessage Check(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            if (uri.Scheme != server.Scheme || uri.Host != server.Host ||
                uri.Port != server.Port || uri.UserInfo.Length != 0)
                throw new HttpRequestException("Request rejected before opening a socket.", Blocked());
            return request;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
            base.Send(Check(request), token);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            base.SendAsync(Check(request), token);
    }
}
