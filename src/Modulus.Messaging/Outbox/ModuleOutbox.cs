using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Modulus.Messaging.Abstractions;
using Modulus.Messaging.Serialization;

namespace Modulus.Messaging.Outbox;

internal sealed record ModuleOutboxRegistration(Type Context, HashSet<Assembly> Assemblies)
{
    internal string Name => Context.Name;

    internal DbContext Resolve(IServiceProvider provider) => (DbContext)provider.GetRequiredService(Context);

    internal static IEnumerable<ModuleOutboxRegistration?> All(IServiceProvider provider)
    {
        yield return null;
        foreach (var module in provider.GetServices<ModuleOutboxRegistration>())
            yield return module;
    }

    internal static IOutboxStore? Store(IServiceProvider provider, ModuleOutboxRegistration? module)
    {
        if (module is not null)
            return new EfOutboxStore(module.Resolve(provider), provider.GetRequiredService<IOutboxNotifier>());

        var store = provider.GetService<IOutboxStore>();
        return store is EfOutboxStore { IsConfigured: false } && provider.GetServices<ModuleOutboxRegistration>().Any()
            ? null : store;
    }
}

internal sealed class ModuleOutbox<TPublisher> : IModuleOutbox<TPublisher>
{
    private readonly DbContext _context;
    private readonly MessageTypeRegistry? _registry;

    public ModuleOutbox(IServiceProvider provider, IEnumerable<ModuleOutboxRegistration> modules)
    {
        if (typeof(IIntegrationEvent).IsAssignableFrom(typeof(TPublisher)))
            throw new InvalidOperationException(
                $"TPublisher must be the publishing class, not the integration event {typeof(TPublisher)}.");

        var module = modules.SingleOrDefault(entry => entry.Assemblies.Contains(typeof(TPublisher).Assembly))
            ?? throw new InvalidOperationException(
                $"Register the assembly of {typeof(TPublisher)} with AddModulusOutbox<TContext>.");
        _context = module.Resolve(provider);
        _registry = provider.GetService<MessageTypeRegistry>();
    }

    public void Add(IIntegrationEvent @event) => Track(@event, null);

    public void Add(IIntegrationEvent @event, DateTimeOffset enqueueAtUtc) => Track(@event, enqueueAtUtc.UtcDateTime);

    private void Track(IIntegrationEvent @event, DateTime? scheduledOnUtc)
    {
        var type = @event.GetType();
        if (_registry is not null && _registry.Resolve(_registry.GetName(type)) != type)
            throw new InvalidOperationException($"Register the event assembly for {type} with AddModulusOutbox<TContext>.");

        _context.Set<OutboxMessage>().Add(EfOutboxStore.CreateMessage(@event, scheduledOnUtc));
    }
}
