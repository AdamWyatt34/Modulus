using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modulus.Messaging.Abstractions;
using Modulus.Messaging.Dispatch;
using Modulus.Messaging.Inbox;
using Modulus.Messaging.Retention;
using Modulus.Messaging.Tests.Outbox;
using Modulus.Messaging.Tests.SecondModule;
using Modulus.Messaging.Transports;
using Shouldly;
using Xunit;

namespace Modulus.Messaging.Tests.Inbox;

public sealed class ModuleInboxTests : IDisposable
{
    private readonly TestDatabase _orders = new();
    private readonly TestDatabase _shipping = new();
    private readonly ShippingHandler _shippingHandler = new();
    private readonly TestLog<ConsumerDispatcher> _log = new();
    private int _calls;
    private readonly TransportEnvelope _envelope;

    public ModuleInboxTests()
    {
        var shipment = new Shipment { OccurredOn = DateTime.UtcNow.AddYears(-1) };
        _envelope = new TransportEnvelope(typeof(Shipment).FullName!, shipment.EventId, null,
            shipment.OccurredOn, JsonSerializer.SerializeToUtf8Bytes(shipment));
    }

    public void Dispose()
    {
        _orders.Dispose();
        _shipping.Dispose();
    }

    private ServiceCollection Services(bool module = true, Func<Task>? onHandle = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<OrdersContext>(_orders.Configure);
        services.AddModulusInbox<OrdersContext>();
        services.AddModulusMessaging(options => options.ConsumerRetry.MaxAttempts = 1);
        services.AddModulusOutbox<ShippingContext>();
        services.AddSingleton<ILogger<ConsumerDispatcher>>(_log);
        if (module)
        {
            services.AddDbContext<ShippingContext>(_shipping.Configure);
            services.AddModulusInbox<ShippingContext>();
        }
        services.AddScoped<IIntegrationEventHandler<Shipment>>(sp =>
            new OrdersHandler(sp.GetRequiredService<OrdersContext>(), () =>
            {
                Interlocked.Increment(ref _calls);
                return onHandle?.Invoke() ?? Task.CompletedTask;
            }));
        services.AddSingleton<IIntegrationEventHandler<Shipment>>(_shippingHandler);
        return services;
    }

    private static async Task CreateTables(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        foreach (var type in new[] { typeof(OrdersContext), typeof(ShippingContext), typeof(InboxDbContext) })
            if (scope.ServiceProvider.GetService(type) is DbContext db)
                await db.Database.EnsureCreatedAsync();
    }

    private Task<MessageDispatchResult> Dispatch(IServiceProvider provider)
        => provider.GetRequiredService<ConsumerDispatcher>().DispatchAsync(_envelope, default);

    [Fact]
    public async Task Redelivery_skips_both_handlers_and_retention_purges_both_inboxes()
    {
        await using var provider = Services().BuildServiceProvider();
        await CreateTables(provider);
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        _calls.ShouldBe(1);
        _shippingHandler.Calls.ShouldBe(1);
        using var scope = provider.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        var shipping = scope.ServiceProvider.GetRequiredService<ShippingContext>();
        (await orders.Set<InboxMessageConsumer>().SingleAsync()).Name.ShouldBe(typeof(OrdersHandler).FullName);
        (await shipping.Set<InboxMessageConsumer>().SingleAsync()).Name.ShouldBe(typeof(ShippingHandler).FullName);
        foreach (var db in new DbContext[] { orders, shipping })
            (await db.Set<InboxMessage>().SingleAsync()).Id.ShouldBe(_envelope.MessageId);

        using var retention = ActivatorUtilities.CreateInstance<MessagingRetentionService>(provider);
        await retention.SweepAsync(default);
        foreach (var db in new DbContext[] { orders, shipping })
        {
            (await db.Set<InboxMessage>().AnyAsync()).ShouldBeFalse();
            (await db.Set<InboxMessageConsumer>().AnyAsync()).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Dead_letter_releases_only_the_failed_handlers_reservation()
    {
        await using var provider = Services().BuildServiceProvider();
        await CreateTables(provider);
        _shippingHandler.Fail = true;
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.DeadLetter);
        using var scope = provider.CreateScope();
        var shipping = scope.ServiceProvider.GetRequiredService<ShippingContext>();
        (await shipping.Set<InboxMessageConsumer>().AnyAsync()).ShouldBeFalse();
        _shippingHandler.Fail = false;
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        _calls.ShouldBe(1);
        _shippingHandler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Inbox_saves_leave_unsaved_handler_changes_tracked()
    {
        var services = Services();
        services.AddScoped<IIntegrationEventHandler<Shipment>, CheckPendingHandler>();
        await using var provider = services.BuildServiceProvider();
        await CreateTables(provider);
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        (await db.Set<Order>().AnyAsync()).ShouldBeFalse();
        (await db.Set<InboxMessageConsumer>().CountAsync()).ShouldBe(2);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("extra")]
    [InlineData("none")]
    public async Task Additional_assembly_uses_claim_then_default_then_warns_once(string mode)
    {
        var services = Services(false);
        if (mode == "default")
            services.AddModulusInbox(_shipping.Configure);
        if (mode == "extra")
            services.AddModulusInbox<OrdersContext>(typeof(ShippingHandler).Assembly);
        await using var provider = services.BuildServiceProvider();
        await CreateTables(provider);
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        (await Dispatch(provider)).ShouldBe(MessageDispatchResult.Acknowledge);
        _shippingHandler.Calls.ShouldBe(mode == "none" ? 2 : 1);
        using var scope = provider.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        (await orders.Set<InboxMessageConsumer>().CountAsync()).ShouldBe(mode == "extra" ? 2 : 1);
        if (mode == "none")
        {
            _log.Messages.Single().ShouldContain(nameof(ShippingHandler));
            _log.Messages.Single().ShouldContain("AddModulusInbox<TContext>");
        }
        else
            _log.Messages.ShouldBeEmpty();
        if (mode == "default")
            (await scope.ServiceProvider.GetRequiredService<InboxDbContext>().InboxMessageConsumers.SingleAsync())
                .Name.ShouldBe(typeof(ShippingHandler).FullName);
    }

    [Fact]
    public async Task Competing_dispatchers_invoke_each_handler_once()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        await using var first = Services(onHandle: () =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }).BuildServiceProvider();
        await using var second = Services().BuildServiceProvider();
        await CreateTables(first);
        var dispatch = Dispatch(first);
        try
        {
            await entered.Task.WaitAsync(timeout);
            await Dispatch(second).WaitAsync(timeout);
            _calls.ShouldBe(1);
            _shippingHandler.Calls.ShouldBe(0);
        }
        finally
        {
            release.SetResult();
            await dispatch.WaitAsync(timeout);
        }
        _calls.ShouldBe(1);
        _shippingHandler.Calls.ShouldBe(1);
    }

    [Fact]
    public void Conflicting_claim_names_both_contexts()
    {
        var services = Services();
        var error = Should.Throw<InvalidOperationException>(() =>
            services.AddModulusInbox<OrdersContext>(typeof(ShippingHandler).Assembly));
        error.Message.ShouldContain(nameof(OrdersContext));
        error.Message.ShouldContain(nameof(ShippingContext));
        error.Message.ShouldContain($": {typeof(ShippingContext).Assembly.GetName().Name}.");
    }

    private sealed class OrdersHandler(OrdersContext db, Func<Task> record) : IIntegrationEventHandler<Shipment>
    {
        public Task Handle(Shipment @event, CancellationToken cancellationToken)
        {
            db.Add(new Order(1));
            return record();
        }
    }

    private sealed class CheckPendingHandler(OrdersContext db) : IIntegrationEventHandler<Shipment>
    {
        public Task Handle(Shipment @event, CancellationToken cancellationToken)
        {
            db.ChangeTracker.Entries<Order>().Single().State.ShouldBe(EntityState.Added);
            return Task.CompletedTask;
        }
    }
}
