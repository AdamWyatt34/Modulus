using Microsoft.Extensions.DependencyInjection;
using Modulus.Mediator.Abstractions;
using Modulus.Mediator.Behaviors;
using Modulus.Mediator.Tests.Fixtures;
using Shouldly;
using Xunit;

namespace Modulus.Mediator.Tests.Behaviors;

public class UnitOfWorkBehaviorTests
{
    [Fact]
    public async Task Handle_SuccessfulCommand_CallsSaveChanges()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(uow)
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(services);

        var result = await behavior.Handle(
            new TestCommand("ok"),
            _ => Task.FromResult(Result.Success()),
            CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        uow.SaveCount.ShouldBe(1);
    }

    [Fact]
    public async Task Handle_FailedCommand_DoesNotCallSaveChanges()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(uow)
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(services);

        var result = await behavior.Handle(
            new TestCommand("fail"),
            _ => Task.FromResult(Result.Failure(Error.Failure("Test", "nope"))),
            CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        uow.SaveCount.ShouldBe(0);
    }

    [Fact]
    public async Task Handle_Query_DoesNotCallSaveChanges()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(uow)
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<GetItemQuery, Result<string>>(services);

        var result = await behavior.Handle(
            new GetItemQuery(42),
            _ => Task.FromResult<Result<string>>("Item-42"),
            CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        uow.SaveCount.ShouldBe(0);
    }

    [Fact]
    public async Task Handle_NoUnitOfWorkRegistered_DoesNotThrow()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(services);

        var result = await behavior.Handle(
            new TestCommand("ok"),
            _ => Task.FromResult(Result.Success()),
            CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Handle_PassesCancellationToken_ToSaveChanges()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(uow)
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(services);
        using var cts = new CancellationTokenSource();

        await behavior.Handle(
            new TestCommand("ok"),
            _ => Task.FromResult(Result.Success()),
            cts.Token);

        uow.LastToken.ShouldBe(cts.Token);
    }

    [Fact]
    public async Task Handle_CommandWithResult_CallsSaveChanges()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(uow)
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<CreateItemCommand, Result<int>>(services);

        var result = await behavior.Handle(
            new CreateItemCommand("ok"),
            _ => Task.FromResult<Result<int>>(7),
            CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        uow.SaveCount.ShouldBe(1);
    }

    // ── Multi-module: one unit of work per module ───────────────────────────────

    private sealed class OrdersDb : RecordingUnitOfWork;

    private sealed class CatalogDb : RecordingUnitOfWork;

    [Fact]
    public async Task Handle_ModuleUnitOfWork_SavesOnlyTheModuleThatOwnsTheCommand()
    {
        // Regression: with AddScoped<IUnitOfWork> per module the container returned the last
        // registration, so commands from every other module succeeded without persisting.
        var services = new ServiceCollection()
            .AddScoped<OrdersDb>()
            .AddScoped<CatalogDb>()
            .AddModuleUnitOfWork<OrdersDb>(typeof(TestCommand).Assembly)
            .AddModuleUnitOfWork<CatalogDb>(typeof(object).Assembly) // stands in for another module's assembly
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(scope.ServiceProvider);

        await behavior.Handle(new TestCommand("ok"), _ => Task.FromResult(Result.Success()), CancellationToken.None);

        scope.ServiceProvider.GetRequiredService<OrdersDb>().SaveCount.ShouldBe(1);
        scope.ServiceProvider.GetRequiredService<CatalogDb>().SaveCount.ShouldBe(0);
    }

    [Fact]
    public async Task Handle_ModuleUnitOfWork_TakesPrecedenceOverPlainRegistration()
    {
        var plain = new RecordingUnitOfWork();
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(plain)
            .AddScoped<OrdersDb>()
            .AddModuleUnitOfWork<OrdersDb>(typeof(TestCommand).Assembly)
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(scope.ServiceProvider);

        await behavior.Handle(new TestCommand("ok"), _ => Task.FromResult(Result.Success()), CancellationToken.None);

        scope.ServiceProvider.GetRequiredService<OrdersDb>().SaveCount.ShouldBe(1);
        plain.SaveCount.ShouldBe(0);
    }

    [Fact]
    public async Task Handle_SeveralDistinctPlainRegistrations_ThrowsBeforeTheHandlerRuns()
    {
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(new OrdersDb())
            .AddSingleton<IUnitOfWork>(new CatalogDb())
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(services);
        var handlerRan = false;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => behavior.Handle(
            new TestCommand("ok"),
            _ => { handlerRan = true; return Task.FromResult(Result.Success()); },
            CancellationToken.None));

        ex.Message.ShouldContain("AddModuleUnitOfWork");
        handlerRan.ShouldBeFalse();
    }

    [Fact]
    public async Task Handle_PlainRegistrationsResolvingToTheSameInstance_DoNotThrow()
    {
        var services = new ServiceCollection()
            .AddScoped<OrdersDb>()
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<OrdersDb>())
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<OrdersDb>())
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var behavior = new UnitOfWorkBehavior<TestCommand, Result>(scope.ServiceProvider);

        await behavior.Handle(new TestCommand("ok"), _ => Task.FromResult(Result.Success()), CancellationToken.None);

        scope.ServiceProvider.GetRequiredService<OrdersDb>().SaveCount.ShouldBe(1);
    }

    [Fact]
    public async Task Handle_Query_DoesNotResolveAnyUnitOfWork()
    {
        // Queries must stay cheap: misconfigured command-side registrations don't affect them.
        var services = new ServiceCollection()
            .AddSingleton<IUnitOfWork>(new OrdersDb())
            .AddSingleton<IUnitOfWork>(new CatalogDb())
            .BuildServiceProvider();
        var behavior = new UnitOfWorkBehavior<GetItemQuery, Result<string>>(services);

        var result = await behavior.Handle(new GetItemQuery(1), _ => Task.FromResult<Result<string>>("x"), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void AddModuleUnitOfWork_RequiresAtLeastOneAssembly()
        => Should.Throw<ArgumentException>(() => new ServiceCollection().AddModuleUnitOfWork<OrdersDb>());

    private class RecordingUnitOfWork : IUnitOfWork
    {
        public int SaveCount { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            SaveCount++;
            LastToken = cancellationToken;
            return Task.FromResult(1);
        }
    }
}
