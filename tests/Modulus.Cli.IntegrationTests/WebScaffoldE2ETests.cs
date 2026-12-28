using System.Text;
using System.Text.Json;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Modulus.Templates;
using Shouldly;
using Xunit;

namespace Modulus.Cli.IntegrationTests;

[Trait("Category", "E2E")]
public class WebScaffoldE2ETests : IDisposable
{
    private readonly TempDirectory _temp = new("modulus-web");
    private readonly FileSystem _files = new();
    private readonly ProcessRunner _runner = new();
    private readonly Log _console = new();
    private string Root => Path.Combine(_temp.Path, "Shop");
    private string Solution => Path.Combine(Root, "Shop.slnx");
    private string Web => Path.Combine(Root, "web");
    private string Host => Path.Combine(Root, "src", "Shop.WebApi");
    private string Catalog => Path.Combine(Web, "src", "modules", "catalog");
    private string Npm => _runner.FindOnPath("npm") ?? throw new InvalidOperationException("Node.js with npm is required for frontend E2E tests.");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Init_web_then_two_modules_build_generate_and_verify()
    {
        await InitAsync();
        _console.Output.ShouldContain("Frontend: OK");
        CheckTemplate("web/package-lock.json");
        CheckTemplate("web/src/routeTree.gen.ts");
        await AddAsync("Catalog");
        await AddAsync("OrderProcessing");
        await BuildAsync();
        await NpmAsync("run", "codegen");
        await NpmAsync("run", "verify");

        var documents = Directory.GetFiles(Path.Combine(Root, "openapi"), "*.json");
        documents.Length.ShouldBe(2);
        foreach (var file in documents)
        {
            var module = Path.GetFileNameWithoutExtension(file)["Shop.WebApi_".Length..];
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var paths = document.RootElement.GetProperty("paths").EnumerateObject().ToArray();
            paths.ShouldNotBeEmpty();
            foreach (var path in paths)
                path.Name.ShouldStartWith($"/api/{module}/");
        }

        var dist = Path.Combine(Web, "dist");
        var wwwroot = Path.Combine(Host, "bin", "Release", "net10.0", "wwwroot");
        foreach (var source in Directory.EnumerateFiles(dist, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(wwwroot, Path.GetRelativePath(dist, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }

        await using var host = await WebApiProcess.StartAsync(Root, "Shop");
        using var client = new HttpClient { BaseAddress = new Uri(host.BaseAddress) };
        foreach (var path in new[] { "/", "/catalog" })
        {
            using var response = await client.GetAsync(path);
            ((int)response.StatusCode).ShouldBe(200);
            (await response.Content.ReadAsStringAsync()).ShouldContain("<div id=\"root\">");
            if (path == "/")
                response.Headers.CacheControl.ShouldNotBeNull().NoCache.ShouldBeTrue();
        }

        var (status, body) = await host.GetAsync("/api/catalog/sample");
        status.ShouldBe(200);
        body.ShouldContain("Catalog module is running");
        (await host.GetAsync("/api/nope")).StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task No_restore_scaffold_verifies_and_catches_drift()
    {
        await InitAsync(noRestore: true);
        Directory.Exists(Path.Combine(Web, "node_modules")).ShouldBeFalse();
        await NpmAsync("ci");
        await NpmAsync("run", "codegen");
        await NpmAsync("run", "verify");
        CheckTemplate("web/src/routeTree.gen.ts");

        await GitAsync("init");
        await CommitAsync();
        await AddAsync("Catalog");
        WriteProduct("Name");
        await BuildAsync();
        await CheckContractsAsync(changed: true);
        await NpmAsync("run", "codegen");
        WriteConsumers("name");
        await NpmAsync("run", "verify");
        await CommitAsync();
        await BuildAsync();
        await CheckContractsAsync(changed: false);

        WriteProduct("Title");
        await BuildAsync();
        await CheckContractsAsync(changed: true);
        await ExpectFailureAsync("codegen:check");
        await NpmAsync("run", "codegen");
        var errors = await ExpectFailureAsync("typecheck");
        errors.ShouldContain("domain/product.ts");
        errors.ShouldContain("queries/product.queries.ts");

        WriteConsumers("title");
        await AddAsync("Billing");
        await BuildAsync();
        await NpmAsync("run", "codegen");
        File.WriteAllText(Path.Combine(Catalog, "screens", "invalid.ts"), "import '@/modules/billing';");
        (await ExpectFailureAsync("arch")).ShouldContain("modules-do-not-reference-each-other");
    }

    [Theory]
    [InlineData("inmemory")]
    [InlineData("rabbitmq")]
    public async Task Init_web_aspire_builds(string transport)
    {
        await InitAsync(noRestore: true, aspire: true, transport: transport);
        await BuildAsync();
    }

    [Fact]
    public async Task Add_web_to_a_built_solution_generates_and_verifies()
    {
        await InitAsync(web: false);
        await AddAsync("Catalog");
        var program = Path.Combine(Host, "Program.cs");
        File.WriteAllText(program, File.ReadAllText(program).ReplaceLineEndings("\r\n"));
        await BuildAsync();
        var contract = Path.Combine(Root, "openapi", "Shop.WebApi_catalog.json");
        var before = File.ReadAllBytes(contract);

        var handler = new AddWebHandler(_files, _runner, _console, new SolutionFinder(_files));
        (await handler.ExecuteAsync(Solution)).ShouldBe(0, _console.Output);
        _console.Output.ShouldContain("Frontend: OK");
        Directory.Exists(Path.Combine(Catalog, "api")).ShouldBeTrue();
        File.Exists(Path.Combine(Catalog, "index.ts")).ShouldBeFalse();
        var edited = File.ReadAllText(program);
        edited.ShouldContain("app.UseStaticFiles();");
        edited.ShouldBe(edited.ReplaceLineEndings("\r\n"));
        await NpmAsync("run", "verify");
        await BuildAsync();
        File.ReadAllBytes(contract).ShouldBe(before);
    }

    private async Task InitAsync(bool web = true, bool noRestore = false, bool aspire = false, string transport = "inmemory")
    {
        if (!aspire)
            _ = Npm;
        var version = E2EPackageFeed.Configure(_temp.Path);
        var handler = new InitHandler(_files, _runner, _console);
        (await handler.ExecuteAsync("Shop", _temp.Path, aspire, transport, true, version,
            noRestore: noRestore, includeWeb: web)).ShouldBe(0, _console.Output);
    }

    private void CheckTemplate(string path)
    {
        var expected = new TemplateEngine().GenerateWeb("Shop").Single(file => file.RelativePath == path);
        File.ReadAllBytes(Path.Combine(Root, path)).ShouldBe(Encoding.UTF8.GetBytes(expected.Content));
    }

    private async Task AddAsync(string module)
    {
        var handler = new AddModuleHandler(_files, _runner, _console, new SolutionFinder(_files));
        (await handler.ExecuteAsync(module, Solution, false)).ShouldBe(0, _console.Output);
    }

    private async Task BuildAsync()
    {
        var (exit, errors) = await CapturingProcessRunner.BuildAsync(Solution, Root);
        exit.ShouldBe(0, errors);
    }

    private async Task NpmAsync(params string[] args)
    {
        var (exit, output) = await CapturingProcessRunner.RunAsync(Npm, args, Web);
        exit.ShouldBe(0, output);
    }

    private async Task<string> ExpectFailureAsync(string script)
    {
        var (exit, output) = await CapturingProcessRunner.RunAsync(Npm, ["run", script], Web);
        exit.ShouldNotBe(0, output);
        return output.Replace('\\', '/');
    }

    private async Task GitAsync(params string[] args)
    {
        var (exit, output) = await CapturingProcessRunner.RunAsync("git", args, Root);
        exit.ShouldBe(0, output);
    }

    private async Task CommitAsync()
    {
        await GitAsync("add", ".");
        await GitAsync("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Scaffold");
    }

    private async Task CheckContractsAsync(bool changed)
    {
        await GitAsync("add", "--intent-to-add", "openapi");
        var (exit, output) = await CapturingProcessRunner.RunAsync("git", ["diff", "--exit-code", "--", "openapi"], Root);
        exit.ShouldBe(changed ? 1 : 0, output);
    }

    private void WriteProduct(string property)
    {
        var path = Path.Combine(Root, "src", "Modules", "Catalog", "src", "Catalog.Api", "GetProduct.cs");
        File.WriteAllText(path, $$"""
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;
            using Shop.BuildingBlocks.Infrastructure.Endpoints;

            namespace Shop.Catalog.Api.Endpoints;

            public sealed record ProductDto(string {{property}});

            public sealed class GetProduct : IEndpoint
            {
                public void MapEndpoint(IEndpointRouteBuilder app)
                {
                    app.MapGet("/product", () => Results.Ok(new ProductDto("Widget")))
                        .WithName("GetCatalogProduct")
                        .Produces<ProductDto>(StatusCodes.Status200OK);
                }
            }
            """);
    }

    private void WriteConsumers(string property)
    {
        Directory.CreateDirectory(Path.Combine(Catalog, "domain"));
        var source = $$"""
            import type { ProductDto } from '../api/types/ProductDto';
            export const label = (product: ProductDto) => product.{{property}};
            """;
        File.WriteAllText(Path.Combine(Catalog, "domain", "product.ts"), source);
        File.WriteAllText(Path.Combine(Catalog, "queries", "product.queries.ts"), source);
    }

    private sealed class Log : IConsoleOutput
    {
        private readonly StringBuilder _output = new();
        public string Output => _output.ToString();
        public void WriteLine(string message) => _output.AppendLine(message);
        public void WriteSuccess(string message) => WriteLine(message);
        public void WriteError(string message) => WriteLine(message);
    }
}
