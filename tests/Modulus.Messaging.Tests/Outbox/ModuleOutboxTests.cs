using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Modulus.Mediator;
using Modulus.Mediator.Abstractions;
using Modulus.Mediator.Behaviors;
using Modulus.Messaging.Abstractions;
using Modulus.Messaging.HealthChecks;
using Modulus.Messaging.Outbox;
using Modulus.Messaging.Retention;
using Modulus.Messaging.Tests.Fixtures;
using Modulus.Messaging.Tests.SecondModule;
using Modulus.Messaging.Transports;
using Shouldly;
using Xunit;

namespace Modulus.Messaging.Tests.Outbox;

internal sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options), IUnitOfWork
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>();
        modelBuilder.Entity<OutboxMessage>();
        modelBuilder.Entity<InboxMessage>();
        modelBuilder.Entity<InboxMessageConsumer>().HasKey(row => new { row.InboxMessageId, row.Name });
    }
}

internal sealed record Order(int Id);
internal sealed record PlaceOrder : ICommand;

internal sealed class TestDatabase : IDisposable
{
    private readonly SqliteConnection _anchor = new(new SqliteConnectionStringBuilder
    {
        DataSource = Guid.NewGuid().ToString("N"),
        Mode = SqliteOpenMode.Memory,
        Cache = SqliteCacheMode.Shared,
        Pooling = false,
    }.ToString());

    public TestDatabase() => _anchor.Open();
    public void Configure(DbContextOptionsBuilder options) => options.UseSqlite(_anchor.ConnectionString);
    public void Dispose() => _anchor.Dispose();
}

internal sealed class TestLog<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
        Func<TState, Exception?, string> format)
    {
        if (IsEnabled(level))
            Messages.Add(format(state, error));
    }
}

public sealed class ModuleOutboxTests : IDisposable
{
    private readonly TestDatabase _orders = new();
    private readonly TestDatabase _shipping = new();
    private readonly FakeMessageTransport _transport = new();
    private readonly TestLog<OutboxDispatcher> _log = new();

    public void Dispose()
    {
        _orders.Dispose();
        _shipping.Dispose();
    }

    private ServiceCollection Services(bool shipping = true, int batchSize = 1)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<OrdersContext>(_orders.Configure);
        services.AddModuleUnitOfWork<OrdersContext>(typeof(PlaceOrder).Assembly);
        services.AddModulusOutbox<OrdersContext>();
        services.AddModulusMessaging(options =>
        {
            options.OutboxBatchSize = batchSize;
            options.OutboxPollInterval = TimeSpan.FromMinutes(1);
        });
        services.AddSingleton<IMessageTransport>(_transport);
        services.AddSingleton<ILogger<OutboxDispatcher>>(_log);
        if (shipping)
        {
            services.AddDbContext<ShippingContext>(_shipping.Configure);
            services.AddModulusOutbox<ShippingContext>();
        }
        return services;
    }

    private static async Task Seed<T>(IServiceProvider provider, int count) where T : DbContext
    {
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<T>();
        await context.Database.EnsureCreatedAsync();
        var outbox = scope.ServiceProvider.GetRequiredService<IModuleOutbox<T>>();
        for (var i = 0; i < count; i++)
            outbox.Add(new Shipment());
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task Full_batch_still_dispatches_other_module_and_uses_publishers_table()
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<OrdersContext>(provider, 2);
        await Seed<ShippingContext>(provider, 1);
        var check = ActivatorUtilities.CreateInstance<OutboxBacklogHealthCheck>(provider,
            new ModulusMessagingHealthCheckOptions { OutboxDegradedThreshold = 3 });
        var health = await check.CheckHealthAsync(new HealthCheckContext());
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Data["pending"].ShouldBe(3);
        health.Data["pending:OrdersContext"].ShouldBe(2);
        health.Data["pending:ShippingContext"].ShouldBe(1);

        var dispatcher = provider.GetRequiredService<IOutboxDispatcher>();
        (await dispatcher.DispatchPendingAsync()).ShouldBe(1);
        _transport.Published.Count.ShouldBe(2);
        using var scope = provider.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrdersContext>().Set<OutboxMessage>();
        var shipping = scope.ServiceProvider.GetRequiredService<ShippingContext>().Set<OutboxMessage>();
        (await orders.CountAsync(row => row.ProcessedAt != null)).ShouldBe(1);
        (await shipping.SingleAsync()).ProcessedAt.ShouldNotBeNull();
        (await dispatcher.DispatchPendingAsync()).ShouldBe(1);
        _transport.Published.Count.ShouldBe(3);

        foreach (var rows in new[] { orders, shipping })
            await rows.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProcessedAt, DateTime.UtcNow.AddYears(-1)));
        using var retention = ActivatorUtilities.CreateInstance<MessagingRetentionService>(provider);
        await retention.SweepAsync(default);
        (await orders.AnyAsync()).ShouldBeFalse();
        (await shipping.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Health_check_counts_the_other_outboxes_when_one_fails()
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<ShippingContext>(provider, 2);

        var health = await CheckBacklog(provider);

        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(nameof(OrdersContext));
        health.Description.ShouldNotContain(nameof(ShippingContext));
        health.Exception.ShouldBeOfType<SqliteException>();
        health.Data["pending:ShippingContext"].ShouldBe(2);
        health.Data.ShouldNotContainKey("pending");
    }

    [Fact]
    public async Task Health_check_names_every_outbox_that_fails()
    {
        await using var provider = Services().BuildServiceProvider();

        var health = await CheckBacklog(provider);

        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(nameof(OrdersContext));
        health.Description.ShouldContain(nameof(ShippingContext));
        health.Exception.ShouldBeOfType<AggregateException>().InnerExceptions.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Health_check_stops_at_the_first_outbox_once_cancelled()
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<OrdersContext>(provider, 0);
        await Seed<ShippingContext>(provider, 0);

        var health = await CheckBacklog(provider, new CancellationToken(canceled: true));

        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(nameof(OrdersContext));
        health.Description.ShouldNotContain(nameof(ShippingContext));
    }

    private static Task<HealthCheckResult> CheckBacklog(IServiceProvider provider, CancellationToken cancellationToken = default)
        => ActivatorUtilities.CreateInstance<OutboxBacklogHealthCheck>(provider, new ModulusMessagingHealthCheckOptions())
            .CheckHealthAsync(new HealthCheckContext
            {
                Registration = new HealthCheckRegistration("outbox", _ => null!, HealthStatus.Unhealthy, tags: null),
            }, cancellationToken);

    [Fact]
    public async Task Broken_module_waits_for_poll_interval_while_other_module_drains()
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<ShippingContext>(provider, 2);
        var dispatcher = provider.GetRequiredService<IOutboxDispatcher>();
        (await dispatcher.DispatchPendingAsync()).ShouldBe(1);
        (await dispatcher.DispatchPendingAsync()).ShouldBe(1);
        _log.Messages.Single().ShouldContain(nameof(OrdersContext));
        _transport.Published.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Command_result_controls_the_whole_save(bool success)
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<OrdersContext>(provider, 0);
        using (var scope = provider.CreateScope())
        {
            var behavior = new UnitOfWorkBehavior<PlaceOrder, Result>(scope.ServiceProvider);
            await behavior.Handle(new PlaceOrder(), _ =>
            {
                scope.ServiceProvider.GetRequiredService<OrdersContext>().Add(new Order(1));
                var outbox = scope.ServiceProvider.GetRequiredService<IModuleOutbox<PlaceOrder>>();
                outbox.Add(new Shipment());
                outbox.Add(new Shipment(), DateTimeOffset.UtcNow.AddDays(1));
                return Task.FromResult(success ? Result.Success() : Result.Failure(Error.Failure("Order", "Rejected")));
            }, default);
        }
        using var verify = provider.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<OrdersContext>();
        (await db.Set<Order>().CountAsync()).ShouldBe(success ? 1 : 0);
        (await db.Set<OutboxMessage>().CountAsync()).ShouldBe(success ? 2 : 0);
        (await db.Set<OutboxMessage>().AnyAsync(row => row.ScheduledOnUtc != null)).ShouldBe(success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_or_missing_save_stores_nothing(bool attempt)
    {
        await using var provider = Services().BuildServiceProvider();
        await Seed<OrdersContext>(provider, 0);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        db.Add(new Order(1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Add(new Order(1));
        scope.ServiceProvider.GetRequiredService<IModuleOutbox<Order>>().Add(new Shipment());
        if (attempt)
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        (await db.Set<OutboxMessage>().AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Module_only_host_validates_and_rejects_unregistered_types()
    {
        await using var provider = Services(false).BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await Seed<OrdersContext>(provider, 0);
        (await provider.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync()).ShouldBe(0);
        _log.Messages.ShouldBeEmpty();
        using var scope = provider.CreateScope();
        var error = Should.Throw<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IModuleOutbox<ShippingContext>>());
        error.Message.ShouldContain(nameof(ShippingContext));
        error.Message.ShouldContain("AddModulusOutbox<TContext>");
        var outbox = scope.ServiceProvider.GetRequiredService<IModuleOutbox<Order>>();
        Should.Throw<InvalidOperationException>(() => outbox.Add(new Shipment())).Message.ShouldContain(nameof(Shipment));
        await Should.ThrowAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IOutboxStore>().Save(new Shipment()));
    }

    [Fact]
    public void Claimed_event_cannot_be_the_publisher()
    {
        using var provider = Services().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var error = Should.Throw<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IModuleOutbox<Shipment>>());
        error.Message.ShouldContain(nameof(Shipment));
        error.Message.ShouldContain("publishing class");
    }

    [Fact]
    public void Duplicate_registration_merges_and_conflicting_claim_names_both_contexts()
    {
        var services = Services(false);
        services.AddModulusOutbox<OrdersContext>(typeof(Shipment).Assembly);
        var error = Should.Throw<InvalidOperationException>(() => services.AddModulusOutbox<ShippingContext>());
        error.Message.ShouldContain(nameof(ShippingContext));
        error.Message.ShouldContain(nameof(OrdersContext));
        error.Message.ShouldContain($": {typeof(ShippingContext).Assembly.GetName().Name}.");
    }

    [Fact]
    public async Task Default_store_saves_immediately_in_its_own_database()
    {
        var services = Services(false);
        services.AddModulusOutbox(_shipping.Configure);
        await using var provider = services.BuildServiceProvider();
        await Seed<OrdersContext>(provider, 0);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        await db.Database.EnsureCreatedAsync();
        await scope.ServiceProvider.GetRequiredService<IOutboxStore>().Save(new TestOrderCreatedEvent
            { OrderId = 1, CustomerName = "Sam" });
        (await db.OutboxMessages.CountAsync()).ShouldBe(1);
        (await scope.ServiceProvider.GetRequiredService<OrdersContext>().Set<OutboxMessage>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Custom_store_registered_last_is_dispatched()
    {
        var services = Services(false);
        services.AddDbContext<ShippingContext>(_shipping.Configure);
        services.AddScoped<IOutboxStore>(sp => new EfOutboxStore(sp.GetRequiredService<ShippingContext>(),
            sp.GetRequiredService<IOutboxNotifier>()));
        await using var provider = services.BuildServiceProvider();
        await Seed<OrdersContext>(provider, 0);
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ShippingContext>().Database.EnsureCreatedAsync();
        await scope.ServiceProvider.GetRequiredService<IOutboxStore>().Save(new TestOrderCreatedEvent
            { OrderId = 1, CustomerName = "Sam" });
        (await provider.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync()).ShouldBe(1);
        _transport.Published.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Two_dispatchers_publish_each_row_once()
    {
        var services = Services(batchSize: 2);
        await using var second = services.BuildServiceProvider();
        var gate = new BlockingTransport(_transport);
        services.AddSingleton<IMessageTransport>(gate);
        await using var first = services.BuildServiceProvider();
        await Seed<OrdersContext>(first, 2);
        await Seed<ShippingContext>(first, 0);
        var timeout = TimeSpan.FromSeconds(10);
        var dispatch = first.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(timeout);
            (await second.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync().WaitAsync(timeout)).ShouldBe(0);
            _transport.Published.ShouldBeEmpty();
            _log.Messages.ShouldBeEmpty();
        }
        finally
        {
            gate.Release.SetResult();
            await dispatch.WaitAsync(timeout);
        }
        _transport.Published.Select(e => e.MessageId).Distinct().Count().ShouldBe(2);
        _transport.Published.Count.ShouldBe(2);
    }

    private sealed class BlockingTransport(FakeMessageTransport transport) : IMessageTransport
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PublishAsync(TransportEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            await transport.PublishAsync(envelope, cancellationToken);
        }

        public Task StartConsumingAsync(IReadOnlyList<TransportSubscription> subscriptions,
            Func<TransportEnvelope, CancellationToken, Task<MessageDispatchResult>> onMessage,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task StopConsumingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
