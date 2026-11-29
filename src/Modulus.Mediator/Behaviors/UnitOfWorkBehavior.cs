using Microsoft.Extensions.DependencyInjection;
using Modulus.Mediator.Abstractions;

namespace Modulus.Mediator.Behaviors;

/// <summary>
/// Pipeline behavior that commits an <see cref="IUnitOfWork"/> after a successful command.
/// </summary>
/// <remarks>
/// <para>
/// In a modular monolith every module has its own unit of work. Register each one with
/// <see cref="ServiceCollectionExtensions.AddModuleUnitOfWork{TUnitOfWork}"/>, keyed by the
/// assemblies that hold that module's commands; the behavior then saves the unit of work that owns
/// the command's assembly.
/// </para>
/// <para>
/// Without a module registration it falls back to a plain <see cref="IUnitOfWork"/> registration
/// (the single-module setup), and is a no-op when none is registered. If several different plain
/// registrations exist it throws before the handler runs: resolving just one of them is what
/// silently dropped every other module's changes before 4.1.
/// </para>
/// Queries and failed results bypass the commit.
/// </remarks>
public sealed class UnitOfWorkBehavior<TRequest, TResponse>(IServiceProvider serviceProvider)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
    where TResponse : Result
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (!IsCommand(request))
            return await next(cancellationToken).ConfigureAwait(false);

        // Resolve before the handler runs so a misconfiguration fails the command up front
        // instead of after its side effects.
        var uow = ResolveUnitOfWork(request.GetType());

        var response = await next(cancellationToken).ConfigureAwait(false);

        if (response.IsSuccess && uow is not null)
            await uow.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return response;
    }

    private IUnitOfWork? ResolveUnitOfWork(Type requestType)
    {
        if (serviceProvider is IKeyedServiceProvider keyed
            && keyed.GetKeyedService(typeof(IUnitOfWork), UnitOfWorkKeys.For(requestType.Assembly)) is IUnitOfWork moduleUnitOfWork)
        {
            return moduleUnitOfWork;
        }

        IUnitOfWork? single = null;
        foreach (var candidate in serviceProvider.GetServices<IUnitOfWork>())
        {
            if (single is null)
            {
                single = candidate;
            }
            else if (!ReferenceEquals(single, candidate))
            {
                throw new InvalidOperationException(
                    $"Multiple IUnitOfWork registrations found while handling {requestType.Name}, and none is registered for its " +
                    $"assembly '{requestType.Assembly.GetName().Name}'. Only one of them would be saved, silently dropping the others' " +
                    "changes. Register each module's unit of work with services.AddModuleUnitOfWork<TDbContext>(moduleAssembly) " +
                    "instead of services.AddScoped<IUnitOfWork>(...).");
            }
        }

        return single;
    }

    private static bool IsCommand(TRequest request)
    {
        if (request is ICommand)
            return true;

        foreach (var iface in request.GetType().GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(ICommand<>))
                return true;
        }

        return false;
    }
}
