using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Modulus.Messaging.Abstractions;

namespace Modulus.Messaging.Inbox;

internal sealed record ModuleInbox(Type Context, HashSet<Assembly> Assemblies)
{
    internal DbContext Resolve(IServiceProvider provider) => (DbContext)provider.GetRequiredService(Context);

    internal static IInboxStore? Store(IServiceProvider provider, ModuleInbox? module)
        => module is null ? provider.GetService<IInboxStore>() : new EfInboxStore(module.Resolve(provider));
}
