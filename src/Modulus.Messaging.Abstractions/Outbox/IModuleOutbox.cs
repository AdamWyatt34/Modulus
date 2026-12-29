namespace Modulus.Messaging.Abstractions;

/// <summary>
/// Queues integration events in the publishing module's own outbox. Nothing is stored until that module's
/// context saves. UnitOfWorkBehavior saves after a successful command, and the scaffolded BaseDbContext saves
/// events queued by domain event handlers. Any other caller, such as an integration event handler, must call
/// SaveChangesAsync itself or the event is lost.
/// </summary>
/// <typeparam name="TPublisher">
/// The publishing class, never the event. Its assembly selects the module: pass that assembly to
/// AddModulusOutbox&lt;TContext&gt;, unless it is the context's own, which is always included.
/// </typeparam>
public interface IModuleOutbox<TPublisher>
{
    /// <summary>Stages the event for dispatch once the module's context has saved.</summary>
    void Add(IIntegrationEvent @event);

    /// <summary>Stages the event for dispatch no earlier than <paramref name="enqueueAtUtc"/>.</summary>
    void Add(IIntegrationEvent @event, DateTimeOffset enqueueAtUtc);
}
