using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

public static class LoopbackClient
{
    public static HttpClient Create(Uri server, X509Certificate2? certificate = null)
    {
        if (server.Host != "127.0.0.1" || server.Scheme != (certificate is null ? "http" : "https"))
            throw new InvalidOperationException("Only the test server is allowed.");

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, token) =>
            {
                var target = context.DnsEndPoint;
                if (target.Host != server.Host || target.Port != server.Port)
                    throw new InvalidOperationException("Blocked test destination.");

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
        return new(handler) { BaseAddress = new(server, "/api/v1/"), Timeout = TimeSpan.FromSeconds(5) };
    }
}
