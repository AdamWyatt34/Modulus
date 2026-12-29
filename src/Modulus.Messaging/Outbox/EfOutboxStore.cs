using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Modulus.Messaging.Abstractions;

namespace Modulus.Messaging.Outbox;

internal sealed class EfOutboxStore : IOutboxStore
{
    private readonly DbContext? _context;
    private DbContext Context => _context ?? throw new InvalidOperationException(
        "Register OutboxDbContext with AddModulusOutbox(options => ...) to use the default outbox.");
    internal bool IsConfigured => _context is not null;
    private readonly IOutboxNotifier _notifier;

    public EfOutboxStore(OutboxDbContext dbContext, IOutboxNotifier notifier)
        : this((DbContext)dbContext, notifier) { }

    internal EfOutboxStore(DbContext? dbContext, IOutboxNotifier notifier)
    {
        _context = dbContext;
        _notifier = notifier;
    }

    public Task Save(IIntegrationEvent @event, CancellationToken cancellationToken = default)
        => SaveCore(@event, scheduledOnUtc: null, cancellationToken);

    public Task Save(IIntegrationEvent @event, DateTimeOffset enqueueAtUtc, CancellationToken cancellationToken = default)
        => SaveCore(@event, enqueueAtUtc.UtcDateTime, cancellationToken);

    internal static OutboxMessage CreateMessage(IIntegrationEvent @event, DateTime? scheduledOnUtc)
    {
        // Save runs inside the caller's request flow, so the ambient activity is the business
        // operation — captured on the row so the (much later) dispatch can link back to it.
        var activity = Activity.Current;

        return new OutboxMessage
        {
            Id = @event.EventId,
            EventType = @event.GetType().AssemblyQualifiedName!,
            Payload = JsonSerializer.Serialize(@event, @event.GetType()),
            CreatedAt = @event.OccurredOn,
            ScheduledOnUtc = scheduledOnUtc,
            TraceParent = activity?.Id,
            TraceState = string.IsNullOrEmpty(activity?.TraceStateString) ? null : activity.TraceStateString,
        };
    }

    private async Task SaveCore(IIntegrationEvent @event, DateTime? scheduledOnUtc, CancellationToken cancellationToken)
    {
        Context.Set<OutboxMessage>().Add(CreateMessage(@event, scheduledOnUtc));
        await Context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Only signal when the row is already visible; inside a transaction the
        // commit-time notify comes from OutboxNotifyingInterceptor (auto-attached by
        // AddModulusOutbox), and coalescing absorbs the overlap when both fire.
        if (Context.Database.CurrentTransaction is null && Transaction.Current is null)
            _notifier.Notify();
    }

    public async Task<IReadOnlyList<OutboxMessage>> ClaimPending(
        string ownerId,
        TimeSpan lease,
        int batchSize,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        var utcNow = DateTime.UtcNow;

        // Step 1: find candidates without taking a lock on them yet. AsNoTracking + Select(Id)
        // keeps this a cheap read; the eligibility predicate is identical to pre-4.0 GetPending
        // plus the claim clause (unclaimed, or a lease that has already expired).
        var candidateIds = await Context.Set<OutboxMessage>()
            .AsNoTracking()
            .Where(m => m.ProcessedAt == null
                && m.Attempts < maxAttempts
                && (m.NextAttemptOnUtc == null || m.NextAttemptOnUtc <= utcNow)
                && (m.ScheduledOnUtc == null || m.ScheduledOnUtc <= utcNow)
                && (m.ClaimedUntil == null || m.ClaimedUntil < utcNow))
            .OrderBy(m => m.CreatedAt)
            .Take(batchSize)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (candidateIds.Count == 0)
            return [];

        // Step 2: atomic claim. The WHERE repeats the FULL eligibility predicate from step 1 —
        // not just the claim clause — evaluated fresh against the current row state rather than
        // the step-1 snapshot. The claim clause alone makes each row single-winner (whichever
        // claimant's UPDATE commits first wins it; every later UPDATE no longer matches), but a
        // competitor can do more than claim in the gap: it can claim, fail the publish, and
        // MarkAsFailed — which clears the claim while bumping Attempts/NextAttemptOnUtc. Against
        // a claim-only re-check, this stale candidate list would then re-claim a row that just
        // became dead-lettered or entered retry backoff, publishing past maxAttempts or inside
        // the backoff window. Re-checking eligibility closes that: a row mutated into
        // ineligibility between the steps simply drops out of the match set.
        var claimedUntil = utcNow + lease;
        await Context.Set<OutboxMessage>()
            .Where(m => candidateIds.Contains(m.Id)
                && m.ProcessedAt == null
                && m.Attempts < maxAttempts
                && (m.NextAttemptOnUtc == null || m.NextAttemptOnUtc <= utcNow)
                && (m.ScheduledOnUtc == null || m.ScheduledOnUtc <= utcNow)
                && (m.ClaimedUntil == null || m.ClaimedUntil < utcNow))
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.ClaimedBy, ownerId).SetProperty(m => m.ClaimedUntil, claimedUntil),
                cancellationToken).ConfigureAwait(false);

        // Step 3: re-fetch only the rows this call actually won. A candidate lost to a
        // competitor between steps 1 and 2 does not match ClaimedBy == ownerId here and is
        // silently absent — that is exactly the desired outcome, not an error.
        return await Context.Set<OutboxMessage>()
            .AsNoTracking()
            .Where(m => candidateIds.Contains(m.Id) && m.ClaimedBy == ownerId && m.ClaimedUntil > utcNow)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountPending(
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        // Future-scheduled rows are deliberately excluded: unlike retry backoff (which is
        // outstanding work pushed back by failures), a not-yet-due scheduled message is not
        // backlog and must not trip the backlog health check.
        var utcNow = DateTime.UtcNow;

        return await Context.Set<OutboxMessage>()
            .AsNoTracking()
            .CountAsync(
                m => m.ProcessedAt == null
                    && m.Attempts < maxAttempts
                    && (m.ScheduledOnUtc == null || m.ScheduledOnUtc <= utcNow),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task MarkAsProcessed(
        string ownerId,
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        var idList = ids.ToList();

        // ClaimedBy == ownerId guards against a lease takeover: if this pass ran long enough
        // that another owner reclaimed one of these rows in the meantime, that row is no
        // longer this owner's to stamp — it silently drops out of the affected set instead of
        // being marked processed on the loser's say-so.
        await Context.Set<OutboxMessage>()
            .Where(m => idList.Contains(m.Id) && m.ClaimedBy == ownerId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.ProcessedAt, DateTime.UtcNow),
                cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkAsFailed(
        string ownerId,
        Guid messageId,
        string error,
        DateTime? nextAttemptOnUtc,
        CancellationToken cancellationToken = default)
    {
        // Single set-based ExecuteUpdate instead of the old load-modify-save: the previous
        // pattern raced Attempts under multi-instance polling (two readers loading the same row,
        // both incrementing from the same stale value, one increment silently lost). The
        // ClaimedBy guard is the same lease-takeover protection as MarkAsProcessed; clearing the
        // claim (rather than leaving it to expire) makes a durably-recorded failure immediately
        // reclaimable once nextAttemptOnUtc elapses, instead of idling out the rest of this
        // pass's lease first.
        await Context.Set<OutboxMessage>()
            .Where(m => m.Id == messageId && m.ClaimedBy == ownerId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(m => m.Attempts, m => m.Attempts + 1)
                    .SetProperty(m => m.LastError, error)
                    .SetProperty(m => m.NextAttemptOnUtc, nextAttemptOnUtc)
                    .SetProperty(m => m.ClaimedBy, (string?)null)
                    .SetProperty(m => m.ClaimedUntil, (DateTime?)null),
                cancellationToken).ConfigureAwait(false);
    }
}
