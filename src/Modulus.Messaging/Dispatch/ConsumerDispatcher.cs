using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modulus.Messaging.Abstractions;
using Modulus.Messaging.Diagnostics;
using Modulus.Messaging.Inbox;
using Modulus.Messaging.Internals;
using Modulus.Messaging.Serialization;
using Modulus.Messaging.Transports;

namespace Modulus.Messaging.Dispatch;

/// <summary>
/// The transport-agnostic consumer pipeline: resolves the event type, deserializes,
/// and invokes every registered handler inside a DI scope, wrapped with inbox
/// idempotency and in-process exponential retry per <see cref="MessagingOptions.ConsumerRetry"/>.
/// Idempotency is reservation-based: each <c>(EventId, handlerName)</c> pair is claimed in the
/// inbox before the handler runs, so concurrent duplicate deliveries execute a handler exactly
/// once, and a crashed owner's reservation goes stale
/// (<see cref="MessagingOptions.ConsumerReservationTimeout"/>) and is taken over by a
/// redelivery or dead-letter replay — preserving at-least-once delivery. Only after all
/// retries are exhausted does it hand the message back to the transport for dead-lettering.
/// </summary>
internal sealed class ConsumerDispatcher(
    IServiceScopeFactory scopeFactory,
    MessageTypeRegistry typeRegistry,
    ILogger<ConsumerDispatcher> logger,
    MessagingOptions options,
    MessagingMetrics metrics)
{
    private readonly ConcurrentDictionary<Type, byte> _warned = new();
    private static readonly ActivitySource Source = new(MessagingDiagnostics.ActivitySourceName);

    public async Task<MessageDispatchResult> DispatchAsync(
        TransportEnvelope envelope,
        CancellationToken cancellationToken)
    {
        // One Consumer span per delivery, parented on the producer context that rode the
        // envelope headers across the broker — this is what makes end-to-end traces possible.
        // It spans the whole in-process retry loop; Activity.Current flows into handlers (and
        // any TracingBehavior-instrumented mediator calls they make) for free.
        using var activity = StartConsumeActivity(envelope);

        var result = await DispatchCoreAsync(envelope, activity, cancellationToken).ConfigureAwait(false);

        activity?.SetTag("modulus.outcome", result switch
        {
            MessageDispatchResult.Acknowledge => "acknowledge",
            MessageDispatchResult.Retry => "retry",
            _ => "dead_letter",
        });
        if (result == MessageDispatchResult.DeadLetter)
            activity?.SetStatus(ActivityStatusCode.Error, "Message was dead-lettered.");

        return result;
    }

    private static Activity? StartConsumeActivity(TransportEnvelope envelope)
    {
        var activity = TraceContextPropagation.TryExtract(envelope.Headers, out var parentContext)
            ? Source.StartActivity($"{envelope.MessageType} process", ActivityKind.Consumer, parentContext)
            : Source.StartActivity($"{envelope.MessageType} process", ActivityKind.Consumer);

        activity?.SetTag("modulus.message_id", envelope.MessageId);
        activity?.SetTag("modulus.message_type", envelope.MessageType);
        return activity;
    }

    private async Task<MessageDispatchResult> DispatchCoreAsync(
        TransportEnvelope envelope,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        // A fan-out transport's redelivery copy targeted at a different endpoint: not ours.
        if (RedeliveryHeaders.IsForeignRedelivery(envelope, EndpointNameResolver.Resolve(options)))
        {
            activity?.SetTag("modulus.dispatch", "foreign_redelivery");
            return MessageDispatchResult.Acknowledge;
        }

        var eventType = typeRegistry.Resolve(envelope.MessageType);
        if (eventType is null)
        {
            logger.LogWarning(
                "Received message {MessageId} with unknown or disallowed type {MessageType}. Acknowledging without dispatch.",
                envelope.MessageId,
                envelope.MessageType);
            activity?.SetTag("modulus.dispatch", "unknown_type");
            return MessageDispatchResult.Acknowledge;
        }

        object? @event;
        try
        {
            @event = MessageSerializer.Deserialize(envelope.Body, eventType);
        }
        catch (JsonException ex)
        {
            logger.LogError(
                ex,
                "Message {MessageId} of type {MessageType} has an unreadable body. Dead-lettering without retry.",
                envelope.MessageId,
                envelope.MessageType);
            metrics.ConsumerDeadLettered(envelope.MessageType);
            activity?.SetTag("modulus.dispatch", "deserialize_failed");
            return MessageDispatchResult.DeadLetter;
        }

        if (@event is not IIntegrationEvent integrationEvent)
        {
            logger.LogError(
                "Message {MessageId} of type {MessageType} deserialized to null or a non-event. Dead-lettering without retry.",
                envelope.MessageId,
                envelope.MessageType);
            metrics.ConsumerDeadLettered(envelope.MessageType);
            return MessageDispatchResult.DeadLetter;
        }

        var maxAttempts = Math.Max(1, options.ConsumerRetry.MaxAttempts);

        // Handlers whose reservation this dispatch already holds: a retry attempt must
        // re-execute them rather than see its own reservation as foreign and back off.
        var reservedByThisDispatch = new Dictionary<string, ModuleInbox?>(StringComparer.Ordinal);

        if (options.ConsumerRetryMode == ConsumerRetryMode.Broker)
        {
            return await DispatchBrokerRetryAsync(
                envelope, eventType, integrationEvent, maxAttempts, reservedByThisDispatch, activity, cancellationToken)
                .ConfigureAwait(false);
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await HandleOnce(eventType, integrationEvent, reservedByThisDispatch, cancellationToken).ConfigureAwait(false);
                return MessageDispatchResult.Acknowledge;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt == maxAttempts)
                {
                    logger.LogError(
                        ex,
                        "Message {MessageId} of type {MessageType} failed after {Attempts} attempts and is being dead-lettered.",
                        envelope.MessageId,
                        envelope.MessageType,
                        attempt);
                    metrics.ConsumerDeadLettered(envelope.MessageType);

                    // Release this dispatch's own reservations so a prompt DLQ replay can
                    // reserve and execute immediately instead of failing with
                    // InboxReservationPendingException against a still-fresh reservation for
                    // up to ConsumerReservationTimeout.
                    await ReleaseReservationsAsync(integrationEvent.EventId, reservedByThisDispatch, cancellationToken)
                        .ConfigureAwait(false);

                    return MessageDispatchResult.DeadLetter;
                }

                logger.LogWarning(
                    ex,
                    "Message {MessageId} of type {MessageType} failed (attempt {Attempt} of {Max}). Retrying.",
                    envelope.MessageId,
                    envelope.MessageType,
                    attempt,
                    maxAttempts);
                metrics.ConsumerRetry(envelope.MessageType);
                activity?.SetTag("modulus.attempt", attempt + 1);

                var delay = RetryDelayCalculator.GetDelay(options.ConsumerRetry, attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        return MessageDispatchResult.DeadLetter;
    }

    /// <summary>
    /// Broker-native retry: one handler pass per delivery, with the attempt number carried in
    /// the message's <see cref="RedeliveryHeaders.AttemptHeader"/>. On failure with attempts
    /// remaining, this dispatch's own reservations are released (the delayed redelivery may
    /// arrive well inside <see cref="MessagingOptions.ConsumerReservationTimeout"/>) and
    /// <see cref="MessageDispatchResult.Retry"/> tells the transport to schedule the copy —
    /// no in-process sleep, so the concurrency slot frees immediately and the backoff
    /// survives a crash.
    /// </summary>
    private async Task<MessageDispatchResult> DispatchBrokerRetryAsync(
        TransportEnvelope envelope,
        Type eventType,
        IIntegrationEvent integrationEvent,
        int maxAttempts,
        Dictionary<string, ModuleInbox?> reservedByThisDispatch,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        var attempt = RedeliveryHeaders.GetAttempt(envelope);
        activity?.SetTag("modulus.attempt", attempt);

        try
        {
            await HandleOnce(eventType, integrationEvent, reservedByThisDispatch, cancellationToken).ConfigureAwait(false);
            return MessageDispatchResult.Acknowledge;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (attempt >= maxAttempts)
            {
                logger.LogError(
                    ex,
                    "Message {MessageId} of type {MessageType} failed after {Attempts} attempts and is being dead-lettered.",
                    envelope.MessageId,
                    envelope.MessageType,
                    attempt);
                metrics.ConsumerDeadLettered(envelope.MessageType);

                await ReleaseReservationsAsync(integrationEvent.EventId, reservedByThisDispatch, cancellationToken)
                    .ConfigureAwait(false);

                return MessageDispatchResult.DeadLetter;
            }

            logger.LogWarning(
                ex,
                "Message {MessageId} of type {MessageType} failed (attempt {Attempt} of {Max}). Scheduling broker redelivery.",
                envelope.MessageId,
                envelope.MessageType,
                attempt,
                maxAttempts);
            metrics.ConsumerRetry(envelope.MessageType);

            await ReleaseReservationsAsync(integrationEvent.EventId, reservedByThisDispatch, cancellationToken)
                .ConfigureAwait(false);

            return MessageDispatchResult.Retry;
        }
    }

    private async Task HandleOnce(
        Type eventType,
        IIntegrationEvent @event,
        Dictionary<string, ModuleInbox?> reservedByThisDispatch,
        CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();

        var handlers = HandlerInvoker.GetHandlers(scope.ServiceProvider, eventType);
        if (handlers.Count == 0)
            return;

        var modules = scope.ServiceProvider.GetServices<ModuleInbox>().ToArray();
        var saved = new HashSet<Type>();
        foreach (var handler in handlers)
        {
            var module = modules.SingleOrDefault(entry => entry.Assemblies.Contains(handler.HandlerType.Assembly));
            // Inbox saves and tracker clears must never touch the handler's pending changes.
            using var inboxScope = module is null ? null : scopeFactory.CreateScope();
            var inboxStore = ModuleInbox.Store(inboxScope?.ServiceProvider ?? scope.ServiceProvider, module);
            if (inboxStore is null)
            {
                if (modules.Length > 0 && _warned.TryAdd(handler.HandlerType, 0))
                    logger.LogWarning("Duplicates for {Handler} are undetected. Register its assembly with AddModulusInbox<TContext>.",
                        handler.Name);
                await HandleTimed(handler, @event, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (saved.Add(module?.Context ?? typeof(InboxDbContext)))
                await inboxStore.Save(@event, cancellationToken).ConfigureAwait(false);

            if (!reservedByThisDispatch.ContainsKey(handler.Name))
            {
                var alreadyProcessed = await inboxStore
                    .HasBeenProcessed(@event.EventId, handler.Name, cancellationToken)
                    .ConfigureAwait(false);

                if (alreadyProcessed)
                {
                    metrics.InboxDeduplicated(handler.Name);
                    continue;
                }

                var reserved = await inboxStore
                    .TryReserve(@event.EventId, handler.Name, options.ConsumerReservationTimeout, cancellationToken)
                    .ConfigureAwait(false);

                if (!reserved)
                {
                    // The pair may have completed between the check and the reserve.
                    if (await inboxStore.HasBeenProcessed(@event.EventId, handler.Name, cancellationToken).ConfigureAwait(false))
                    {
                        metrics.InboxDeduplicated(handler.Name);
                        continue;
                    }

                    throw new InboxReservationPendingException(@event.EventId, handler.Name);
                }

                reservedByThisDispatch.Add(handler.Name, module);
            }

            await HandleTimed(handler, @event, cancellationToken).ConfigureAwait(false);
            await inboxStore.MarkConsumerProcessed(@event.EventId, handler.Name, cancellationToken).ConfigureAwait(false);

            // Completed pairs are covered by the HasBeenProcessed fast path from here on;
            // dropping them keeps a later retry from re-executing a succeeded handler.
            reservedByThisDispatch.Remove(handler.Name);
        }
    }

    private async Task HandleTimed(
        HandlerDescriptor handler,
        IIntegrationEvent @event,
        CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            await handler.Handle(@event, cancellationToken).ConfigureAwait(false);
            metrics.HandlerDuration(Stopwatch.GetElapsedTime(start).TotalMilliseconds, handler.Name, "success");
        }
        catch
        {
            metrics.HandlerDuration(Stopwatch.GetElapsedTime(start).TotalMilliseconds, handler.Name, "failure");
            throw;
        }
    }

    // Best-effort: releasing is a courtesy to a future replay, not a correctness requirement
    // (the reservation would otherwise simply go stale after ConsumerReservationTimeout, same
    // as before this dispatch existed). A release failure must not mask the dead-letter
    // outcome already decided by the caller, so each handler's release is isolated.
    private async Task ReleaseReservationsAsync(
        Guid eventId,
        IReadOnlyDictionary<string, ModuleInbox?> reservations,
        CancellationToken cancellationToken)
    {
        foreach (var (handlerName, module) in reservations)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var inboxStore = ModuleInbox.Store(scope.ServiceProvider, module);
                if (inboxStore is null)
                    continue;

                await inboxStore.ReleaseReservation(eventId, handlerName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to release the inbox reservation for handler {HandlerName} on message {EventId} after dead-lettering. " +
                    "It will remain reserved until the timeout elapses.",
                    handlerName,
                    eventId);
            }
        }
    }
}
