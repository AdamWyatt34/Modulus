using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Modulus.Messaging.Inbox;
using Modulus.Messaging.Outbox;

namespace Modulus.Messaging.DependencyInjection;

public static class ModulusMessagingApplicationBuilderExtensions
{
    /// <summary>
    /// Applies pending EF Core migrations for whichever Modulus messaging contexts the host has
    /// registered (<see cref="OutboxDbContext"/> and/or <see cref="InboxDbContext"/>). Contexts
    /// that were not registered via <c>AddModulusOutbox</c> / <c>AddModulusInbox</c> are silently
    /// skipped, so this is safe to call from any host regardless of whether messaging is wired.
    /// Non-relational providers (such as <c>UseInMemoryDatabase</c> in tests) are also skipped
    /// so the call is a no-op in that scenario.
    /// </summary>
    /// <remarks>
    /// Modulus.Messaging ships no migrations. When a messaging context owns its tables, generate the
    /// migrations in the host project and set <c>MigrationsAssembly</c> to it. A context without migrations
    /// is skipped, which is expected when the application's own DbContext owns the outbox table.
    /// </remarks>
    public static async Task UseModulusMessagingMigrationsAsync(
        this IHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);

        await using var scope = host.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;

        await MigrateAsync(provider.GetService<OutboxDbContext>(), provider, cancellationToken).ConfigureAwait(false);
        await MigrateAsync(provider.GetService<InboxDbContext>(), provider, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateAsync(DbContext? context, IServiceProvider provider, CancellationToken cancellationToken)
    {
        if (context is null || !context.Database.IsRelational())
            return;

        if (!context.Database.GetMigrations().Any())
        {
            provider.GetService<ILoggerFactory>()?.CreateLogger(context.GetType()).LogInformation(
                "Skipping migrations for {Context} because {MigrationsAssembly} contains none for this context.",
                context.GetType().Name, context.GetService<IMigrationsAssembly>().Assembly.GetName().Name);
            return;
        }

        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }
}
