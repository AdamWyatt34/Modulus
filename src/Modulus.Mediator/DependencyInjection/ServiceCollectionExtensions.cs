using Microsoft.Extensions.DependencyInjection;
using Modulus.Mediator.Abstractions;

namespace Modulus.Mediator;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Modulus mediator. Use the source-generated <c>AddModulusHandlers()</c>
    /// extension method to register command, query, and event handlers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Optional callback to configure <see cref="MediatorOptions"/> — for example
    /// <c>o.PublishStrategy = PublishStrategy.Parallel</c>. Not registering the mediator through
    /// this overload (or omitting the callback) keeps the pre-4.0 default: <see cref="PublishStrategy.Sequential"/>.
    /// </param>
    public static IServiceCollection AddModulusMediator(
        this IServiceCollection services,
        Action<MediatorOptions>? configure = null)
    {
        var options = new MediatorOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddScoped<IMediator, Mediator>();
        return services;
    }

    /// <summary>
    /// Registers a module's unit of work for the commands declared in <paramref name="commandAssemblies"/>
    /// (typically the module's Application assembly). <see cref="Behaviors.UnitOfWorkBehavior{TRequest, TResponse}"/>
    /// saves this unit of work — and only this one — after a successful command from those assemblies.
    /// </summary>
    /// <remarks>
    /// Use this instead of <c>services.AddScoped&lt;IUnitOfWork&gt;(...)</c> whenever more than one
    /// module has a unit of work: with plain registrations the container returns only the last
    /// one, so the other modules' commands report success without persisting.
    /// <typeparamref name="TUnitOfWork"/> must itself be registered (e.g. via <c>AddDbContext</c>).
    /// </remarks>
    /// <typeparam name="TUnitOfWork">The module's unit of work, usually its DbContext.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="commandAssemblies">Assemblies whose commands this unit of work commits. At least one.</param>
    public static IServiceCollection AddModuleUnitOfWork<TUnitOfWork>(
        this IServiceCollection services,
        params System.Reflection.Assembly[] commandAssemblies)
        where TUnitOfWork : class, IUnitOfWork
    {
        ArgumentNullException.ThrowIfNull(commandAssemblies);
        if (commandAssemblies.Length == 0)
            throw new ArgumentException("Pass at least one assembly containing the module's commands.", nameof(commandAssemblies));

        foreach (var assembly in commandAssemblies)
        {
            services.AddKeyedScoped<IUnitOfWork>(
                Behaviors.UnitOfWorkKeys.For(assembly),
                static (sp, _) => sp.GetRequiredService<TUnitOfWork>());
        }

        return services;
    }

    /// <summary>
    /// Registers an open-generic pipeline behavior that wraps every mediator request.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="behaviorType">An open-generic type implementing <see cref="IPipelineBehavior{TRequest, TResponse}"/>.</param>
    public static IServiceCollection AddPipelineBehavior(
        this IServiceCollection services,
        Type behaviorType)
    {
        services.AddTransient(typeof(IPipelineBehavior<,>), behaviorType);
        return services;
    }
}
