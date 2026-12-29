using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Modulus.Messaging.Outbox;

namespace Modulus.Messaging.HealthChecks;

/// <summary>
/// Reports outbox backlog depth: the number of unprocessed, not-yet-dead-lettered outbox rows.
/// A growing backlog means dispatch is failing or falling behind the publish rate. Hosts
/// without a registered <see cref="IOutboxStore"/> are reported healthy.
/// </summary>
internal sealed class OutboxBacklogHealthCheck(
    IServiceScopeFactory scopeFactory,
    MessagingOptions messagingOptions,
    ModulusMessagingHealthCheckOptions options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var registrations = scopeFactory.CreateScope();
        var data = new Dictionary<string, object>();
        var pending = 0;
        var configured = false;
        foreach (var module in ModuleOutboxRegistration.All(registrations.ServiceProvider))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var store = ModuleOutboxRegistration.Store(scope.ServiceProvider, module);
                if (store is null)
                    continue;

                configured = true;
                var count = await store.CountPending(messagingOptions.RetryPolicy.MaxAttempts, cancellationToken)
                    .ConfigureAwait(false);
                pending += count;
                if (module is not null)
                    data[$"pending:{module.Name}"] = count;
            }
            catch (Exception ex)
            {
                return new HealthCheckResult(context.Registration.FailureStatus,
                    $"Outbox backlog query failed for {module?.Name ?? nameof(OutboxDbContext)}.", ex);
            }
        }

        if (!configured)
            return HealthCheckResult.Healthy("No outbox is configured.");

        data["pending"] = pending;
        if (pending >= options.OutboxUnhealthyThreshold)
        {
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                $"Outbox backlog is {pending} (unhealthy at {options.OutboxUnhealthyThreshold}).",
                data: data);
        }

        if (pending >= options.OutboxDegradedThreshold)
        {
            return HealthCheckResult.Degraded(
                $"Outbox backlog is {pending} (degraded at {options.OutboxDegradedThreshold}).",
                data: data);
        }

        return HealthCheckResult.Healthy($"Outbox backlog is {pending}.", data);
    }
}
