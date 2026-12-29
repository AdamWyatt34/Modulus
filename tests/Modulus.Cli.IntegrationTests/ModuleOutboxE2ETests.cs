using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Shouldly;
using Xunit;

namespace Modulus.Cli.IntegrationTests;

[Trait("Category", "E2E")]
public sealed class ModuleOutboxE2ETests
{
    [Fact]
    public async Task Command_and_domain_handler_publish_to_the_consuming_modules_inbox()
    {
        using var temp = new TempDirectory("modulus-module-outbox");
        var files = new FileSystem();
        var runner = new ProcessRunner();
        var console = new ConsoleOutput();
        var finder = new SolutionFinder(files);
        var version = E2EPackageFeed.Configure(temp.Path);
        var root = Path.Combine(temp.Path, "Shop");
        var solution = Path.Combine(root, "Shop.slnx");
        var init = new InitHandler(files, runner, console);
        (await init.ExecuteAsync("Shop", temp.Path, false, "inmemory", noGit: true, modulusKitVersion: version)).ShouldBe(0);
        var add = new AddModuleHandler(files, runner, console, finder);
        foreach (var module in new[] { "Orders", "Shipping" })
            (await add.ExecuteAsync(module, solution, noEndpoints: false)).ShouldBe(0);

        (await new AddEventHandler(files, console, finder)
            .ExecuteAsync("OrderPlaced", "Orders", solution, properties: null)).ShouldBe(0);
        (await new AddConsumerHandler(files, console, finder)
            .ExecuteAsync("OrderPlaced", "Shipping", solution, eventModule: null)).ShouldBe(0);

        const string sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
        var props = Path.Combine(root, "Directory.Packages.props");
        var versions = XDocument.Load(props);
        var sqlServer = versions.Descendants("PackageVersion")
            .Single(p => (string?)p.Attribute("Include") == "Microsoft.EntityFrameworkCore.SqlServer");
        sqlServer.AddAfterSelf(new XElement("PackageVersion", new XAttribute("Include", sqlite), sqlServer.Attribute("Version")!));
        versions.Save(props);

        string Module(string module) => Path.Combine(root, "src", "Modules", module);
        string Infrastructure(string module) => Path.Combine(Module(module), "src", module + ".Infrastructure");
        string Database(string module) => Path.Combine(temp.Path, module + ".db");
        foreach (var module in new[] { "Orders", "Shipping" })
        {
            var projectPath = Path.Combine(Infrastructure(module), module + ".Infrastructure.csproj");
            var project = XDocument.Load(projectPath);
            project.Root!.Add(new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", sqlite))));
            project.Save(projectPath);
            var registration = Path.Combine(Infrastructure(module), module + "Module.cs");
            var source = File.ReadAllText(registration);
            var start = source.IndexOf("options.UseSqlServer(", StringComparison.Ordinal);
            start.ShouldBeGreaterThan(0);
            var end = source.IndexOf("))", start, StringComparison.Ordinal) + 2;
            var useSqlite = "options.UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = "
                + JsonSerializer.Serialize(Database(module)) + ", Pooling = false }.ToString())";
            File.WriteAllText(registration, source.Replace(source[start..end], useSqlite));
            File.WriteAllText(Path.Combine(Module(module), "tests", module + ".Tests.Integration", "SchemaTests.cs"), $$"""
                using Microsoft.EntityFrameworkCore;
                using Modulus.Messaging.Abstractions;
                using Shop.{{module}}.Infrastructure.Persistence;
                using Xunit;

                public class SchemaTests
                {
                    [Fact]
                    public void Messaging_tables_use_module_schema()
                    {
                        var options = new DbContextOptionsBuilder<{{module}}DbContext>().UseSqlServer().Options;
                        using var db = new {{module}}DbContext(options, null!);
                        foreach (var type in new[] { typeof(OutboxMessage), typeof(InboxMessage), typeof(InboxMessageConsumer) })
                        {
                            var entity = db.Model.FindEntityType(type)!;
                            Assert.Equal("{{module.ToLowerInvariant()}}", entity.GetSchema());
                            Assert.Equal(type.Name + "s", entity.GetTableName());
                        }
                    }
                }
                """);
        }

        var marker = Path.Combine(temp.Path, "consumed");
        var consumer = Path.Combine(Infrastructure("Shipping"), "IntegrationEventHandlers", "OrderPlacedHandler.cs");
        File.WriteAllText(consumer, File.ReadAllText(consumer).Replace("return Task.CompletedTask;",
            $"File.AppendAllLines({JsonSerializer.Serialize(marker)}, [@event.EventId.ToString()]); return Task.CompletedTask;"));
        File.WriteAllText(Path.Combine(Module("Orders"), "src", "Orders.Application", "PlaceOrder.cs"), """
            using Modulus.Mediator.Abstractions;
            using Modulus.Messaging.Abstractions;
            using Shop.Orders.Integration.IntegrationEvents;

            namespace Shop.Orders.Application;

            public sealed record PlaceOrder : ICommand;
            public sealed record Placed(Guid Id, DateTime OccurredOnUtc) : IDomainEvent;

            public sealed class PlaceOrderHandler(IModuleOutbox<PlaceOrderHandler> outbox) : ICommandHandler<PlaceOrder>
            {
                public Task<Result> Handle(PlaceOrder command, CancellationToken cancellationToken)
                {
                    outbox.Add(new OrderPlaced());
                    return Task.FromResult(Result.Success());
                }
            }

            public sealed class PlacedHandler(IModuleOutbox<PlacedHandler> outbox) : IDomainEventHandler<Placed>
            {
                public Task Handle(Placed domainEvent, CancellationToken cancellationToken)
                {
                    outbox.Add(new OrderPlaced());
                    return Task.CompletedTask;
                }
            }
            """);
        File.WriteAllText(Path.Combine(Infrastructure("Orders"), "Order.cs"), """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Modulus.Mediator.Abstractions;
            using Shop.BuildingBlocks.Domain.Entities;
            using Shop.Orders.Application;

            namespace Shop.Orders.Infrastructure;

            public sealed class Order : IHasDomainEvents
            {
                public int Id { get; set; }
                public IReadOnlyCollection<IDomainEvent> DomainEvents { get; private set; } = [new Placed(Guid.NewGuid(), DateTime.UtcNow)];
                public void ClearDomainEvents() => DomainEvents = [];
            }

            public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder) => builder.Ignore(order => order.DomainEvents);
            }
            """);

        var program = Path.Combine(root, "src", "Shop.WebApi", "Program.cs");
        File.WriteAllText(program, "using Modulus.Messaging;\n" + File.ReadAllText(program)
            .Replace("builder.Services.AddAllModules(builder.Configuration);", """
                builder.Services.AddAllModules(builder.Configuration);
                builder.Services.AddHostedService<Seed>();
                builder.Services.AddModulusMessaging(options =>
                    options.Assemblies.Add(Shop.Shipping.Infrastructure.AssemblyReference.Assembly));
                """) + """

            public sealed class Seed(IServiceScopeFactory scopes) : IHostedService
            {
                public async Task StartAsync(CancellationToken token)
                {
                    using var scope = scopes.CreateScope();
                    var services = scope.ServiceProvider;
                    var orders = services.GetRequiredService<Shop.Orders.Infrastructure.Persistence.OrdersDbContext>();
                    var shipping = services.GetRequiredService<Shop.Shipping.Infrastructure.Persistence.ShippingDbContext>();
                    await orders.Database.EnsureCreatedAsync(token);
                    await shipping.Database.EnsureCreatedAsync(token);
                    var mediator = services.GetRequiredService<Modulus.Mediator.Abstractions.IMediator>();
                    var result = await mediator.Send(new Shop.Orders.Application.PlaceOrder(), token);
                    if (!result.IsSuccess || orders.OutboxMessages.Count() != 1)
                        throw new InvalidOperationException("Command did not commit its event.");
                    orders.Add(new Shop.Orders.Infrastructure.Order());
                    await orders.SaveChangesAsync(token);
                }

                public Task StopAsync(CancellationToken token) => Task.CompletedTask;
            }
            """);

        var (build, errors) = await CapturingProcessRunner.BuildAsync(solution, root);
        build.ShouldBe(0, errors);
        foreach (var module in new[] { "Orders", "Shipping" })
        {
            var tests = Path.Combine(Module(module), "tests", module + ".Tests.Integration");
            var (exit, output) = await CapturingProcessRunner.RunAsync("dotnet",
                ["test", tests, "--no-build", "-c", "Release", "--filter", "FullyQualifiedName~SchemaTests"], root);
            exit.ShouldBe(0, output);
            output.ShouldContain("Passed");
        }

        await using var host = await WebApiProcess.StartAsync(root, "Shop");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && (await Count(Database("Orders"), "OutboxMessages", "ProcessedAt") != 2
            || await Count(Database("Shipping"), "InboxMessageConsumers", "ProcessedOnUtc") != 2))
            await Task.Delay(100);

        (await Count(Database("Orders"), "OutboxMessages", "ProcessedAt")).ShouldBe(2L, host.CapturedOutput);
        (await Count(Database("Shipping"), "InboxMessageConsumers", "ProcessedOnUtc")).ShouldBe(2L, host.CapturedOutput);
        (await Count(Database("Shipping"), "InboxMessages", "Id")).ShouldBe(2L);
        (await Count(Database("Orders"), "InboxMessages", "Id")).ShouldBe(0L);
        (await Count(Database("Shipping"), "OutboxMessages", "Id")).ShouldBe(0L);
        File.ReadAllLines(marker).Distinct().Count().ShouldBe(2);
        Directory.GetFiles(temp.Path, "*.db", SearchOption.AllDirectories).Length.ShouldBe(2);
    }

    private static async Task<long> Count(string path, string table, string column)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column} IS NOT NULL";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
