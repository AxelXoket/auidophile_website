using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Accounts;

internal sealed record PaymentReference(Guid Provider, Guid Operation, Guid Customer, Guid Subscription,
    Guid Transaction, long Minor, string Currency);

internal sealed record PaymentChange(PaymentReference Payment, string Action, Guid? Refund);
internal sealed record SubscriptionSnapshot(PaymentReference Payment, MembershipEvent Period);
internal sealed record DisputeNotice(PaymentReference Payment, Guid CaseId, long Revision, string Stage);

// Only normalized, signed adapter messages enter this boundary. No provider SDK or public route.
internal sealed class PaymentInbox : IDisposable
{
    private enum Channel { Money, Period, Dispute }
    private readonly byte[] money;
    private readonly byte[] periods;

    internal PaymentInbox(ReadOnlySpan<byte> paymentKey, ReadOnlySpan<byte> snapshotKey)
    {
        if (paymentKey.Length != 32 || snapshotKey.Length != 32 ||
            CryptographicOperations.FixedTimeEquals(paymentKey,snapshotKey))
            throw new ArgumentException("Use separate 256-bit signing keys.");
        money = paymentKey.ToArray();
        periods = snapshotKey.ToArray();
    }

    internal Task<int> Record(NpgsqlConnection ledger, IHeaderDictionary headers, byte[] body,
        CancellationToken cancel) => Apply(ledger,headers,body,Channel.Money,cancel);

    internal Task<int> Dispute(NpgsqlConnection ledger, IHeaderDictionary headers, byte[] body,
        CancellationToken cancel) => Apply(ledger,headers,body,Channel.Dispute,cancel);

    internal Task<int> Reconcile(NpgsqlConnection settlement, IHeaderDictionary headers, byte[] body,
        CancellationToken cancel) => Apply(settlement,headers,body,Channel.Period,cancel);

    private async Task<int> Apply(NpgsqlConnection connection, IHeaderDictionary headers, byte[] body,
        Channel channel, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (body.Length>2048) return 413;
        var snapshot = channel == Channel.Period;
        if (!MembershipInbox.VerifySignature(snapshot ? periods : money,headers,body,DateTimeOffset.UtcNow,
            out var id,out var signed)) return 401;

        PaymentChange? change = null;
        SubscriptionSnapshot? update = null;
        DisputeNotice? dispute = null;
        try
        {
            if (snapshot) update = JsonSerializer.Deserialize<SubscriptionSnapshot>(body,MembershipInbox.Protocol);
            else if (channel == Channel.Dispute)
                dispute = JsonSerializer.Deserialize<DisputeNotice>(body,MembershipInbox.Protocol);
            else change = JsonSerializer.Deserialize<PaymentChange>(body,MembershipInbox.Protocol);
        }
        catch (JsonException) { return 400; }
        var payment = change?.Payment ?? update?.Payment ?? dispute?.Payment;
        if (payment is null || payment.Provider==Guid.Empty || payment.Operation==Guid.Empty ||
            payment.Customer==Guid.Empty || payment.Subscription==Guid.Empty || payment.Transaction==Guid.Empty ||
            payment.Minor<=0 || payment.Currency.Length!=3 || payment.Currency.Any(c => c is < 'A' or > 'Z'))
            return 422;

        await using var command = connection.CreateCommand();
        var args = command.Parameters;
        args.AddWithValue(payment.Provider);
        args.AddWithValue(id);
        args.AddWithValue(payment.Operation);
        args.AddWithValue(payment.Customer);
        args.AddWithValue(payment.Subscription);
        args.AddWithValue(payment.Transaction);
        args.AddWithValue(payment.Minor);
        args.AddWithValue(payment.Currency);
        args.AddWithValue(signed);
        if (dispute is not null)
        {
            if (dispute.CaseId == Guid.Empty || dispute.Revision <= 0 || dispute.Stage.Contains('\0')) return 422;
            command.CommandText = "SELECT payments.record_dispute($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)";
            args.AddWithValue(dispute.CaseId);
            args.AddWithValue(dispute.Revision);
            args.AddWithValue(dispute.Stage);
        }
        else if (change is not null)
        {
            if (change.Action is not ("captured" or "failed" or "refund") || change.Refund==Guid.Empty)
                return 422;
            command.CommandText = "SELECT payments.record_event($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)";
            args.AddWithValue(change.Action);
            args.AddWithValue(NpgsqlDbType.Uuid,(object?)change.Refund ?? DBNull.Value);
        }
        else
        {
            var period = update!.Period;
            if (!MembershipInbox.ValidPeriod(period,out var end)) return 422;
            command.CommandText = "SELECT payments.reconcile($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14)";
            args.AddWithValue(period.Reference);
            args.AddWithValue(period.Revision);
            args.AddWithValue(period.State);
            args.AddWithValue(NpgsqlDbType.Text,(object?)period.Cadence ?? DBNull.Value);
            args.AddWithValue(NpgsqlDbType.TimestampTz,(object?)end ?? DBNull.Value);
        }
        return (int)(await command.ExecuteScalarAsync(cancel))!;
    }

    private bool disposed;
    public void Dispose()
    {
        disposed = true;
        CryptographicOperations.ZeroMemory(money);
        CryptographicOperations.ZeroMemory(periods);
    }
}
