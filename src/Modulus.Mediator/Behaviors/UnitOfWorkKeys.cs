using System.Collections.Concurrent;
using System.Reflection;

namespace Modulus.Mediator.Behaviors;

/// <summary>
/// Service keys under which <see cref="ServiceCollectionExtensions.AddModuleUnitOfWork{TUnitOfWork}"/>
/// registers a module's unit of work — one key per assembly that holds the module's commands.
/// </summary>
public static class UnitOfWorkKeys
{
    private const string Prefix = "Modulus.UnitOfWork:";
    private static readonly ConcurrentDictionary<Assembly, string> Cache = new();

    /// <summary>The key for commands declared in <paramref name="assembly"/>.</summary>
    public static string For(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return Cache.GetOrAdd(assembly, static a => Prefix + (a.GetName().Name ?? a.FullName));
    }
}
