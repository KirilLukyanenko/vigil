using Google.Protobuf;
using Npgsql;
using Vigil.Contracts;
using Vigil.Contracts.Common.V1;
using Vigil.Contracts.Ledger.V1;
using Vigil.Messaging;

namespace Vigil.Ledger;

/// <summary>
/// Handles ledger commands from the payments saga. Inbox row, journal postings and the outgoing event commit in
/// one transaction.
/// </summary>
public sealed class LedgerCommandHandler(NpgsqlDataSource dataSource, ILogger<LedgerCommandHandler> logger) : IMessageHandler
{
    public const string ConsumerGroup = "ledger";

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        if (!await Inbox.TryMarkHandledAsync(tx, ConsumerGroup, message.Envelope.MessageId, ct))
        {
            return;
        }

        IMessage? outcome = message.Payload switch
        {
            ReserveFunds c => await ReserveAsync(tx, c, ct),
            CaptureFunds c => Captured(c.PaymentId, c.PayerAccountId, await LedgerStore.CaptureAsync(tx, Parse(c.PaymentId), ct)),
            ReleaseFunds c => Released(c.PaymentId, c.PayerAccountId, await LedgerStore.ReleaseAsync(tx, Parse(c.PaymentId), ct)),
            _ => null,
        };
        if (outcome is null)
        {
            logger.LogWarning("Ignoring unexpected message type {Type}", message.Envelope.Type);
        }
        else
        {
            await Outbox.EnqueueAsync(tx, Topics.LedgerEvents, message.Envelope.Key, outcome, message.Envelope.CorrelationId, ct: ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<IMessage> ReserveAsync(NpgsqlTransaction tx, ReserveFunds c, CancellationToken ct)
    {
        if (!Guid.TryParse(c.PaymentId, out Guid paymentId) || !Guid.TryParse(c.PayerAccountId, out Guid payer))
        {
            throw new LedgerConflictException("ReserveFunds with a malformed payment or payer id");
        }
        if (!Guid.TryParse(c.PayeeAccountId, out Guid payee))
        {
            return Failed(c, "payee_not_found");
        }
        ReserveOutcome outcome = await LedgerStore.ReserveAsync(tx, paymentId, payer, payee, c.Amount?.AmountMinor ?? 0,
            c.Amount?.Currency ?? "", ct);
        return outcome switch
        {
            ReserveOutcome.Reserved r => new FundsReserved
            {
                PaymentId = c.PaymentId,
                PayerAccountId = c.PayerAccountId,
                Amount = new Money { AmountMinor = r.AmountMinor, Currency = r.Currency },
                JournalEntryId = r.EntryId,
            },
            ReserveOutcome.Failed f => Failed(c, f.Reason),
            _ => throw new InvalidOperationException("unknown outcome"),
        };
    }

    private static FundsReservationFailed Failed(ReserveFunds c, string reason) =>
        new() { PaymentId = c.PaymentId, PayerAccountId = c.PayerAccountId, Reason = reason };

    private static FundsCaptured Captured(string paymentId, string payer, Settlement s) => new()
    {
        PaymentId = paymentId,
        PayerAccountId = payer,
        Amount = new Money { AmountMinor = s.AmountMinor, Currency = s.Currency },
        JournalEntryId = s.EntryId,
    };

    private static FundsReleased Released(string paymentId, string payer, Settlement s) => new()
    {
        PaymentId = paymentId,
        PayerAccountId = payer,
        Amount = new Money { AmountMinor = s.AmountMinor, Currency = s.Currency },
        JournalEntryId = s.EntryId,
    };

    private static Guid Parse(string id) =>
        Guid.TryParse(id, out Guid g) ? g : throw new LedgerConflictException($"malformed id '{id}'");
}
