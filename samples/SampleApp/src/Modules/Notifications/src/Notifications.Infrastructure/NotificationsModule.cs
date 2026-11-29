using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Modulus.Mediator;
using Modulus.Mediator.Abstractions;
using SampleApp.BuildingBlocks.Infrastructure.Registration;
using SampleApp.Notifications.Api.Endpoints;
using SampleApp.Notifications.Application.Data;
using SampleApp.Notifications.Infrastructure.Persistence;

namespace SampleApp.Notifications.Infrastructure;

public sealed class NotificationsModule : IModuleRegistration
{
    public static IServiceCollection ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // The scaffold defaults to UseSqlServer(...GetConnectionString("Default")); this sample
        // uses SQLite so it runs anywhere with zero infrastructure.
        services.AddDbContext<NotificationsDbContext>(options =>
            options.UseSqlite(configuration.GetConnectionString("Notifications")));

        // Keyed to this module's command assembly so UnitOfWorkBehavior saves this DbContext, and
        // only this one, after this module's commands.
        services.AddModuleUnitOfWork<NotificationsDbContext>(global::SampleApp.Notifications.Application.AssemblyReference.Assembly);

        services.AddDbContext<NotificationsReadOnlyDbContext>(options =>
            options.UseSqlite(configuration.GetConnectionString("Notifications")));

        services.AddScoped<IQueryDb>(sp => sp.GetRequiredService<NotificationsReadOnlyDbContext>());

        return services;
    }

    public static IEndpointRouteBuilder ConfigureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapNotificationsEndpoints();
        return endpoints;
    }
}
