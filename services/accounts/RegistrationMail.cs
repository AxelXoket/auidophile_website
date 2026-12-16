using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Accounts;

internal sealed class RegistrationMail(AccessSecurity access, NpgsqlDataSource data,
    IDataProtectionProvider protection, TimeProvider clock) : BackgroundService
{
    private sealed record Request(byte[] Login, string Mail, string PasswordHash, string Token, DateTimeOffset Created);
    private readonly Channel<Request> queue = Channel.CreateBounded<Request>(64);
    private readonly ITimeLimitedDataProtector receipts =
        protection.CreateProtector("accounts.registration.v1").ToTimeLimitedDataProtector();

    private string? Open(string? receipt)
    {
        if (string.IsNullOrEmpty(receipt) || receipt.Length > 512) return null;
        try { return receipts.Unprotect(receipt); }
        catch (CryptographicException) { return null; }
    }

    internal string? Enqueue(string name, string mail, string hash, string? receipt)
    {
        // Keep the first code usable on a quick retry. Never carry it to another identity.
        var identity = Convert.ToHexString(access.Index("registration", name + "\n" + mail));
        var previous = Open(receipt);
        string token = previous != null && previous.StartsWith(identity, StringComparison.Ordinal)
            ? previous[identity.Length..] : AccessSecurity.RandomToken();
        string next = receipts.Protect(identity + token, TimeSpan.FromMinutes(10));
        var request = new Request(access.Index("username", name), mail, hash, token, clock.GetUtcNow());
        return queue.Writer.TryWrite(request) ? next : null;
    }

    internal async Task<bool> Confirm(string? receipt, string code, CancellationToken ct)
    {
        if (Open(receipt) is not { Length: 128 } proof) return false;
        string token = proof[64..];
        return await Verify(AccountSession.Digest(token), access.Index("register", token + code), ct);
    }

    private async Task<bool> Verify(byte[] ticket, byte[]? code, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand(
            "SELECT accounts.verify_registration($1,$2) WHERE row_security_active('accounts.collection')");
        cmd.Parameters.AddWithValue(ticket);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, (object?)code ?? DBNull.Value);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(queue.Reader.ReadAllAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
            async (request, ct) =>
            {
                try
                {
                    if (clock.GetUtcNow() - request.Created > TimeSpan.FromSeconds(30) ||
                        !await Deliver(request, ct)) AccessSecurity.DeliveryFailed();
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException
                    or NpgsqlException or TimeoutException)
                {
                    AccessSecurity.DeliveryFailed();
                }
            });

    private async Task<bool> Deliver(Request request, CancellationToken ct)
    {
        string code = RandomNumberGenerator.GetInt32(100000000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        byte[] ticket = AccountSession.Digest(request.Token);
        await using var cmd = data.CreateCommand("""
            SELECT accounts.reserve_registration($1,$2,$3,$4,$5) WHERE row_security_active('accounts.collection')
            """);
        cmd.Parameters.AddWithValue(ticket);
        cmd.Parameters.AddWithValue(request.Login);
        cmd.Parameters.AddWithValue(access.Index("email", request.Mail));
        cmd.Parameters.AddWithValue(request.PasswordHash);
        cmd.Parameters.AddWithValue(access.Index("register", request.Token + code));
        var reserved = await cmd.ExecuteScalarAsync(ct);
        if (reserved is not true) return reserved is false;
        bool sent = false;
        try { return sent = await access.Send(request.Mail, code, ct); }
        finally
        {
            if (!sent) await Verify(ticket, null, CancellationToken.None);
        }
    }
}
