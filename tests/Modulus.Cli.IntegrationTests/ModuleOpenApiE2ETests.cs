using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Shouldly;
using Xunit;

namespace Modulus.Cli.IntegrationTests;

[Trait("Category", "E2E")]
public class ModuleOpenApiE2ETests : IDisposable
{
    private readonly TempDirectory _temp = new("modulus-openapi");
    private readonly FileSystem _files = new();
    private readonly ProcessRunner _runner = new();
    private readonly ConsoleOutput _console = new();

    private string Root => Path.Combine(_temp.Path, "Shop");
    private string Solution => Path.Combine(Root, "Shop.slnx");
    private string Documents => Path.Combine(Root, "openapi");
    private string Host => Path.Combine(Root, "src", "Shop.WebApi");
    private string ProgramPath => Path.Combine(Host, "Program.cs");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Build_writes_one_document_per_module()
    {
        await InitAsync();
        await AddAsync("Catalog");
        await AddAsync("Billing");
        await AddAsync("Notifications", noEndpoints: true);
        ReplaceInFile(ProgramPath, "app.MapAllModuleEndpoints();", """
            app.MapAllModuleEndpoints();
            app.MapGet("/version", () => "1");
            """);
        var catalog = WriteProduct("Catalog", "string Street, string City", """ "1 Main", "Town" """);
        WriteProduct("Billing", "string Line1, string PostalCode, string Country", """ "1 Main", "12345", "US" """);

        var (exit, output) = await CapturingProcessRunner.RunAsync(
            "dotnet", ["build", Solution, "--configuration", "Release", "-p:OpenApiGenerateDocuments=false"], Root);
        exit.ShouldBe(0, output);
        Directory.GetFiles(Documents, "*.json").ShouldBeEmpty();

        await BuildAsync();

        Directory.GetFiles(Documents, "*.json").Select(Path.GetFileName).Order().ShouldBe(
            new[] { "Shop.WebApi_billing.json", "Shop.WebApi_catalog.json" });
        CheckDocument("catalog", ["street", "city"]);
        CheckDocument("billing", ["line1", "postalCode", "country"]);

        ReplaceInFile(catalog, "\"/product\"", "\"/item\"");
        await BuildAsync();
        var paths = ReadDocument("catalog").GetProperty("paths");
        paths.TryGetProperty("/api/catalog/item", out _).ShouldBeTrue();
        paths.TryGetProperty("/api/catalog/product", out _).ShouldBeFalse();

        await using var host = await WebApiProcess.StartAsync(Root, "Shop");
        var (status, body) = await host.GetAsync("/scalar/");
        status.ShouldBe(200);
        body.ShouldContain("openapi/catalog.json");
        body.ShouldContain("openapi/billing.json");
        (await host.GetAsync("/openapi/catalog.json")).StatusCode.ShouldBe(200);
    }

    [Fact]
    public async Task Two_types_with_one_name_in_a_module_fail_the_build()
    {
        await InitAsync();
        await AddAsync("Catalog");
        foreach (var area in new[] { "Shipping", "Returns" })
        {
            File.WriteAllText(Path.Combine(ApiDirectory("Catalog"), area + ".cs"), $$"""
                {{EndpointUsings}}
                namespace Shop.Catalog.Api.{{area}};

                public sealed record AddressDto(string {{area}}Address);

                public sealed class GetAddress : IEndpoint
                {
                    public void MapEndpoint(IEndpointRouteBuilder app)
                    {
                        app.MapGet("/{{area}}", () => Results.Ok(new AddressDto("Town")))
                            .WithName("Get{{area}}Address")
                            .Produces<AddressDto>(StatusCodes.Status200OK);
                    }
                }
                """);
        }

        var (exit, errors) = await CapturingProcessRunner.BuildAsync(Solution, Root);

        exit.ShouldNotBe(0);
        errors.ShouldContain("has two types named 'AddressDto'");
        errors.ShouldContain("Shop.Catalog.Api.Shipping.AddressDto");
        errors.ShouldContain("Shop.Catalog.Api.Returns.AddressDto");
    }

    [Fact]
    public async Task Solutions_without_endpoint_modules_write_no_document()
    {
        await InitAsync();
        await BuildAsync();

        Directory.GetFileSystemEntries(Documents).ShouldBe(new[] { Path.Combine(Documents, ".gitkeep") });
        File.ReadAllLines(Path.Combine(Root, ".gitattributes")).ShouldContain("openapi/*.json linguist-generated text eol=lf");

        await AddAsync("Notifications", noEndpoints: true);
        await BuildAsync();
        Directory.GetFiles(Documents, "*.json").ShouldBeEmpty();
    }

    [Fact]
    public async Task Building_runs_no_migration_and_no_hosted_service()
    {
        await InitAsync();
        await AddAsync("Catalog");
        const string sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
        var props = Path.Combine(Root, "Directory.Packages.props");
        var versions = XDocument.Load(props);
        var sqlServer = versions.Descendants("PackageVersion")
            .Single(p => (string?)p.Attribute("Include") == "Microsoft.EntityFrameworkCore.SqlServer");
        sqlServer.AddAfterSelf(new XElement("PackageVersion", new XAttribute("Include", sqlite), sqlServer.Attribute("Version")!));
        versions.Save(props);
        ReferencePackage(sqlite);

        var database = Path.Combine(_temp.Path, "outbox.db");
        var marker = Path.Combine(_temp.Path, "started");
        Uncomment("using Modulus.Messaging;");
        ReplaceInFile(ProgramPath, "var builder = WebApplication.CreateBuilder(args);", """
            using Modulus.Messaging.DependencyInjection;
            using Microsoft.EntityFrameworkCore;
            var builder = WebApplication.CreateBuilder(args);
            """);
        ReplaceInFile(ProgramPath, "var app = builder.Build();", """
            var app = builder.Build();
            if (!ModuleOpenApiExtensions.IsGeneratingDocuments)
                await app.UseModulusMessagingMigrationsAsync();
            """);
        ReplaceInFile(ProgramPath, "builder.Services.AddAllModules(builder.Configuration);", $$"""
            builder.Services.AddAllModules(builder.Configuration);
            builder.Services.AddModulusMessaging(options => options.Assemblies.Add(typeof(Program).Assembly));
            var sqlite = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = {{JsonSerializer.Serialize(database)}} };
            builder.Services.AddModulusOutbox(o => o.UseSqlite(
                sqlite.ToString(),
                b => b.MigrationsAssembly(typeof(Program).Assembly.GetName().Name)));
            builder.Services.AddHostedService<MarkerService>();
            """);
        File.AppendAllText(ProgramPath, $$"""

            public sealed class MarkerService : IHostedService
            {
                public Task StartAsync(CancellationToken cancellationToken) =>
                    File.WriteAllTextAsync({{JsonSerializer.Serialize(marker)}}, "started", cancellationToken);

                public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            }

            [Microsoft.EntityFrameworkCore.Infrastructure.DbContext(typeof(Modulus.Messaging.Outbox.OutboxDbContext))]
            [Microsoft.EntityFrameworkCore.Migrations.Migration("20260101000000_CreateProbe")]
            public sealed class CreateProbe : Microsoft.EntityFrameworkCore.Migrations.Migration
            {
                protected override void Up(Microsoft.EntityFrameworkCore.Migrations.MigrationBuilder migrationBuilder) =>
                    migrationBuilder.Sql("CREATE TABLE Probe (Id INTEGER PRIMARY KEY)");
            }
            """);

        await BuildAsync();
        File.Exists(database).ShouldBeFalse();
        File.Exists(marker).ShouldBeFalse();

        await using var host = await WebApiProcess.StartAsync(Root, "Shop");
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'Probe'";
        (await command.ExecuteScalarAsync()).ShouldBe(1L, host.CapturedOutput);
        File.Exists(marker).ShouldBeTrue(host.CapturedOutput);
    }

    [Fact]
    public async Task Building_with_a_broker_transport_needs_no_broker()
    {
        await InitAsync(includeAspire: true, transport: "rabbitmq");
        await AddAsync("Catalog");
        ReferencePackage("ModulusKit.Messaging.RabbitMq");
        Uncomment("using Modulus.Messaging;");
        Uncomment("using Modulus.Messaging.RabbitMq;");
        Uncomment("builder.Services.AddModulusMessaging(builder.Configuration, options =>", "});");
        Uncomment("builder.Services.AddModulusRabbitMqTransport();");

        await BuildAsync();

        File.Exists(Path.Combine(Documents, "Shop.WebApi_catalog.json")).ShouldBeTrue();
    }

    private async Task InitAsync(bool includeAspire = false, string transport = "inmemory")
    {
        var version = E2EPackageFeed.Configure(_temp.Path);
        var init = new InitHandler(_files, _runner, _console);
        (await init.ExecuteAsync("Shop", _temp.Path, includeAspire, transport, noGit: true, modulusKitVersion: version)).ShouldBe(0);
    }

    private async Task AddAsync(string module, bool noEndpoints = false)
    {
        var add = new AddModuleHandler(_files, _runner, _console, new SolutionFinder(_files));
        (await add.ExecuteAsync(module, Solution, noEndpoints)).ShouldBe(0);
    }

    private async Task BuildAsync()
    {
        var (exit, errors) = await CapturingProcessRunner.BuildAsync(Solution, Root);
        exit.ShouldBe(0, errors);
    }

    private void ReferencePackage(string package)
    {
        var path = Path.Combine(Host, "Shop.WebApi.csproj");
        var project = XDocument.Load(path);
        project.Root!.Add(new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", package))));
        project.Save(path);
    }

    private static void ReplaceInFile(string path, string original, string replacement)
    {
        var content = File.ReadAllText(path);
        content.ShouldContain(original);
        File.WriteAllText(path, content.Replace(original, replacement));
    }

    private void Uncomment(string first, string? last = null)
    {
        var lines = File.ReadAllLines(ProgramPath);
        var start = Array.FindIndex(lines, line => line.StartsWith("//", StringComparison.Ordinal)
            && line[2..].TrimStart().StartsWith(first, StringComparison.Ordinal));
        start.ShouldBeGreaterThanOrEqualTo(0, first);
        var end = last is null ? start : Array.FindIndex(lines, start, line => line.TrimStart('/', ' ') == last);
        end.ShouldBeGreaterThanOrEqualTo(start, last);
        for (var index = start; index <= end; index++)
        {
            lines[index].ShouldStartWith("//");
            lines[index] = lines[index][2..];
        }

        File.WriteAllLines(ProgramPath, lines);
    }

    private string ApiDirectory(string module) => Path.Combine(Root, "src", "Modules", module, "src", module + ".Api");

    private const string EndpointUsings = """
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Routing;
        using Shop.BuildingBlocks.Infrastructure.Endpoints;
        """;

    private string WriteProduct(string module, string fields, string values)
    {
        var path = Path.Combine(ApiDirectory(module), "GetProduct.cs");
        File.WriteAllText(path, $$"""
            {{EndpointUsings}}
            namespace Shop.{{module}}.Api.Endpoints;

            public sealed record AddressDto({{fields}});
            public enum ProductStatus { Draft, Active, Retired }
            public sealed record ProductDto(Guid Id, string Name, decimal Price, int Stock, ProductStatus Status, AddressDto Warehouse);

            public sealed class GetProduct : IEndpoint
            {
                public void MapEndpoint(IEndpointRouteBuilder app)
                {
                    app.MapGet("/product", () => Results.Ok(new ProductDto(Guid.Empty, "Widget", 9.99m, 3,
                        ProductStatus.Active, new AddressDto({{values}}))))
                        .WithName("Get{{module}}Product")
                        .Produces<ProductDto>(StatusCodes.Status200OK);
                }
            }
            """);
        return path;
    }

    private JsonElement ReadDocument(string module) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(Documents, $"Shop.WebApi_{module}.json")));

    private void CheckDocument(string module, string[] addressFields)
    {
        var document = ReadDocument(module);
        var paths = document.GetProperty("paths");
        paths.TryGetProperty($"/api/{module}/product", out _).ShouldBeTrue();
        foreach (var path in paths.EnumerateObject())
            path.Name.ShouldStartWith($"/api/{module}/");

        var schemas = document.GetProperty("components").GetProperty("schemas");
        schemas.GetProperty("AddressDto").GetProperty("properties").EnumerateObject()
            .Select(p => p.Name).Order().ShouldBe(addressFields.Order());
        schemas.GetProperty("ProductStatus").GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()).ShouldBe(new[] { "Draft", "Active", "Retired" });
        var product = schemas.GetProperty("ProductDto").GetProperty("properties");
        product.GetProperty("price").GetProperty("type").GetString().ShouldBe("number");
        product.GetProperty("stock").GetProperty("type").GetString().ShouldBe("integer");
    }
}
