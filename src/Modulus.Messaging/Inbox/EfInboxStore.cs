using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Modulus.Messaging.Abstractions;

namespace Modulus.Messaging.Inbox;

internal sealed class EfInboxStore : IInboxStore
{
    private readonly DbContext dbContext;

    public EfInboxStore(InboxDbContext dbContext) : this((DbContext)dbContext) { }

    internal EfInboxStore(DbContext dbContext) => this.dbContext = dbContext;

    public async Task Save(IIntegrationEvent @event, CancellationToken cancellationToken = default)
    {
        var exists = await dbContext.Set<InboxMessage>()
            .AsNoTracking()
            .AnyAsync(m => m.Id == @event.EventId, cancellationToken).ConfigureAwait(false);

        if (exists)
            return;

        var message = new InboxMessage
        {
            Id = @event.EventId,
            Type = @event.GetType().AssemblyQualifiedName!,
            Content = JsonSerializer.Serialize(@event, @event.GetType()),
            OccurredOnUtc = @event.OccurredOn,
        };

        dbContext.Set<InboxMessage>().Add(message);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            dbContext.ChangeTracker.Clear();

            // A unique-key violation from a concurrent Save of the same message is the only
            // failure this method may swallow — the row is already there, so the outcome is
            // identical either way. Anything else that surfaces as DbUpdateException (a
            // timeout, a deadlock, a disconnected database) must not be misclassified as that
            // benign race: re-check whether the row actually exists before deciding.
            var stillMissing = !await dbContext.Set<InboxMessage>()
                .AsNoTracking()
                .AnyAsync(m => m.Id == @event.EventId, cancellationToken).ConfigureAwait(false);

            if (stillMissing)
                throw;
        }
    }

    public async Task<bool> HasBeenProcessed(
        Guid messageId,
        string handlerName,
        CancellationToken cancellationToken = default)
    {
        return await dbContext.Set<InboxMessageConsumer>()
            .AsNoTracking()
            .AnyAsync(
                c => c.InboxMessageId == messageId && c.Name == handlerName && c.ProcessedOnUtc != null,
                cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryReserve(
        Guid messageId,
        string handlerName,
        TimeSpan staleAfter,
        CancellationToken cancellationToken = default)
    {
        var reservation = new InboxMessageConsumer
        {
            InboxMessageId = messageId,
            Name = handlerName,
            ReservedOnUtc = DateTime.UtcNow,
        };
        dbContext.Set<InboxMessageConsumer>().Add(reservation);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // Detach so a later claim through this same context reaches the database's PK
            // instead of tripping over the change tracker's identity map.
            dbContext.Entry(reservation).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException)
        {
            // The composite PK claimed the pair for someone else — fall through to takeover.
            dbContext.ChangeTracker.Clear();
        }

        // The row exists: processed, freshly reserved, or abandoned. The predicate makes
        // takeover of an abandoned reservation single-winner — a concurrent takeover moves
        // ReservedOnUtc past the cutoff, so the loser's update matches zero rows.
        var cutoff = DateTime.UtcNow - staleAfter;
        var takenOver = await dbContext.Set<InboxMessageConsumer>()
            .Where(c => c.InboxMessageId == messageId
                && c.Name == handlerName
                && c.ProcessedOnUtc == null
                && c.ReservedOnUtc < cutoff)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.ReservedOnUtc, DateTime.UtcNow),
                cancellationToken).ConfigureAwait(false);

        return takenOver == 1;
    }

    public async Task MarkConsumerProcessed(
        Guid messageId,
        string handlerName,
        CancellationToken cancellationToken = default)
    {
        await dbContext.Set<InboxMessageConsumer>()
            .Where(c => c.InboxMessageId == messageId && c.Name == handlerName)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.ProcessedOnUtc, DateTime.UtcNow),
                cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseReservation(
        Guid messageId,
        string handlerName,
        CancellationToken cancellationToken = default)
    {
        // ProcessedOnUtc == null guards a completed reservation from ever being un-done —
        // only an in-flight, never-succeeded reservation is a candidate for release.
        await dbContext.Set<InboxMessageConsumer>()
            .Where(c => c.InboxMessageId == messageId && c.Name == handlerName && c.ProcessedOnUtc == null)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
