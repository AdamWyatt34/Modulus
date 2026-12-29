using System.Xml.Linq;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Modulus.Cli.Tests.Fakes;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Handlers;

public class AddModuleHandlerTests
{
    private const string HostCsprojPath = @"C:\work\EShop\src\EShop.WebApi\EShop.WebApi.csproj";

    private readonly FakeFileSystem _fs = new();
    private readonly FakeProcessRunner _proc = new();
    private readonly FakeConsole _console = new();

    private AddModuleHandler CreateHandler()
    {
        var solutionFinder = new SolutionFinder(_fs);
        return new AddModuleHandler(_fs, _proc, _console, solutionFinder);
    }

    private void SeedModulusSolution(bool moduleOpenApi = true)
    {
        if (moduleOpenApi)
            _fs.SeedFile(@"C:\work\EShop\src\BuildingBlocks.Infrastructure\OpenApi\ModuleOpenApiExtensions.cs", "");
        _fs.SetCurrentDirectory(@"C:\work\EShop");
        _fs.SeedFile(@"C:\work\EShop\EShop.slnx", "<Solution></Solution>");
        _fs.SeedFile(@"C:\work\EShop\src\EShop.WebApi\Program.cs", """
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddAllModules(builder.Configuration);
            var app = builder.Build();
            app.MapAllModuleEndpoints();
            app.Run();
            """);
        _fs.SeedFile(HostCsprojPath,
            "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\BuildingBlocks.Application\\BuildingBlocks.Application.csproj\" />\n" +
            "    <ProjectReference Include=\"..\\BuildingBlocks.Infrastructure\\BuildingBlocks.Infrastructure.csproj\" />\n" +
            "    <ProjectReference Include=\"..\\BuildingBlocks.Integration\\BuildingBlocks.Integration.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
    }

    [Theory]
    [InlineData("5.0.0", "SaveChangesAsync", "BaseDbContext.cs")]
    [InlineData("5.0.0", "ChangeTracker.Entries<OutboxMessage>()", null)]
    [InlineData("5.0.0", null, null)]
    [InlineData("4.3.0", "SaveChangesAsync", "modulus upgrade")]
    public async Task Messaging_upgrade_note_matches_base_context_and_version(string version, string? source, string? expected)
    {
        SeedModulusSolution();
        _fs.SeedFile(@"C:\work\EShop\Directory.Packages.props", $"""
            <Project><ItemGroup>
              <PackageVersion Include="ModulusKit.Messaging" Version="{version}" />
              <PackageVersion Include="System.Security.Cryptography.Pkcs" Version="10.0.0" />
            </ItemGroup></Project>
            """);
        if (source is not null)
            _fs.SeedFile(@"C:\work\EShop\src\BuildingBlocks.Infrastructure\Persistence\BaseDbContext.cs", source);

        (await CreateHandler().ExecuteAsync("Catalog", null, false)).ShouldBe(0);
        var notes = _console.Lines.Where(line => line.StartsWith("Note:")).ToArray();
        if (expected is null)
            notes.ShouldBeEmpty();
        else
        {
            var note = notes.Single();
            note.ShouldContain(expected);
            note.ShouldContain("https://adamwyatt34.github.io/Modulus/messaging/outbox-pattern#solutions-scaffolded-before-5-0-0");
        }
    }

    [Theory]
    [InlineData("4.3.0", false)]
    [InlineData("5.0.0-alpha.1", true)]
    [InlineData("$(KitVersion)", true)]
    public async Task Module_registration_respects_messaging_major(string version, bool supported)
    {
        SeedModulusSolution();
        _fs.SeedFile(@"C:\work\EShop\Directory.Packages.props", $"""
            <Project><ItemGroup><PackageVersion Include="ModulusKit.Messaging" Version="{version}" /></ItemGroup></Project>
            """);
        (await CreateHandler().ExecuteAsync("Catalog", null, false)).ShouldBe(0);
        var module = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\CatalogModule.cs");
        module.Contains("using Modulus.Messaging;").ShouldBe(supported);
        module.Contains("AddModulusOutbox<CatalogDbContext>").ShouldBe(supported);
        module.Contains("AddModulusInbox<CatalogDbContext>").ShouldBe(supported);
        _console.Lines.Any(line => line.Contains("modulus upgrade") && line.Contains("AddModulusInbox")
            && line.Contains("AddModulusOutbox")).ShouldBe(!supported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyContext_uses_the_utc_converter_only_where_the_solution_has_it(bool hasConverter)
    {
        SeedModulusSolution();
        if (hasConverter)
            _fs.SeedFile(@"C:\work\EShop\src\BuildingBlocks.Infrastructure\Persistence\UtcDateTimeConverter.cs", "");

        (await CreateHandler().ExecuteAsync("Catalog", null, false)).ShouldBe(0);

        var context = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Persistence\CatalogReadOnlyDbContext.cs");
        context.Contains("UtcDateTimeConverter").ShouldBe(hasConverter);
        context.Contains("ConfigureConventions").ShouldBe(hasConverter);
        context.ShouldContain("UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);");
        context.ShouldContain("modelBuilder.HasDefaultSchema(\"catalog\");");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WithoutCentralPkcsVersion_OmitsSecurityPin(bool noEndpoints)
    {
        SeedModulusSolution();
        _fs.SeedFile(@"C:\work\EShop\Directory.Packages.props", """
            <Project><ItemGroup><!-- <PackageVersion Include="System.Security.Cryptography.Pkcs" Version="1.0.0" /> --></ItemGroup></Project>
            """);

        (await CreateHandler().ExecuteAsync("Catalog", null, noEndpoints)).ShouldBe(0);

        var project = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Catalog.Infrastructure.csproj");
        project.ShouldNotContain("System.Security.Cryptography.Pkcs");
        project.ShouldNotContain("Direct pin:");
        XDocument.Parse(project).Descendants("PackageReference").Select(p => p.Attribute("Include")!.Value)
            .ShouldBe(new[] { "ModulusKit.Analyzers", "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational", "Microsoft.EntityFrameworkCore.SqlServer" });
        _console.Lines.Count(line => line == "Note: Directory.Packages.props has no version for System.Security.Cryptography.Pkcs, so 'Catalog' is created without that security pin. To add it, declare a PackageVersion there and a PackageReference in Catalog.Infrastructure.csproj.").ShouldBe(1);
    }

    [Theory]
    [InlineData("""<ItemGroup><PackageVersion Include="System.Security.Cryptography.Pkcs" Version="10.0.4" /></ItemGroup>""")]
    [InlineData("""<Import Project="SharedVersions.props" />""")]
    public async Task ExecuteAsync_WithCentralPkcsVersionOrImport_KeepsSecurityPin(string content)
    {
        SeedModulusSolution();
        _fs.SeedFile(@"C:\work\EShop\Directory.Packages.props", $"<Project>{content}</Project>");

        (await CreateHandler().ExecuteAsync("Catalog", null, false)).ShouldBe(0);

        var project = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Catalog.Infrastructure.csproj");
        project.ShouldContain("<PackageReference Include=\"System.Security.Cryptography.Pkcs\" />");
        _console.Lines.ShouldNotContain(line => line.Contains("System.Security.Cryptography.Pkcs"));
    }

    [Fact]
    public async Task AddModule_creates_expected_project_structure()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);

        // Source projects
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Domain\Catalog.Domain.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Application\Catalog.Application.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Catalog.Infrastructure.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Integration\Catalog.Integration.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Catalog.Api.csproj").ShouldBeTrue();

        // Test projects
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Unit\Catalog.Tests.Unit.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Integration\Catalog.Tests.Integration.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Architecture\Catalog.Tests.Architecture.csproj").ShouldBeTrue();

        // Key source files
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\CatalogModule.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Persistence\CatalogDbContext.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Endpoints\CatalogEndpointRegistration.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Endpoints\GetSample.cs").ShouldBeTrue();

        // Sample query files
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Application\Samples\GetSampleQuery.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Application\Samples\GetSampleQueryHandler.cs").ShouldBeTrue();

        // Integration test files
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Integration\CatalogIntegrationTestBase.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Integration\CatalogEndpointTests.cs").ShouldBeTrue();
    }

    [Fact]
    public async Task AddModule_module_class_implements_IModuleRegistration()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var content = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\CatalogModule.cs");
        content.ShouldContain("IModuleRegistration");
        content.ShouldContain("ConfigureServices");
        content.ShouldContain("ConfigureEndpoints");
        content.ShouldContain("MapCatalogEndpoints");
    }

    [Fact]
    public async Task AddModule_rejects_invalid_csharp_identifier()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("123Bad", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("123Bad"));
    }

    [Fact]
    public async Task AddModule_rejects_duplicate_module()
    {
        SeedModulusSolution();
        _fs.SeedDirectory(@"C:\work\EShop\src\Modules\Catalog");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("already exists"));
    }

    [Fact]
    public async Task AddModule_with_no_endpoints_skips_api_project()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        // No Api project
        _fs.AllFiles.Keys.ShouldNotContain(k =>
            k.Contains("Catalog.Api", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddModule_with_no_endpoints_removes_api_from_arch_tests()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        var archTestPath = _fs.AllFiles.Keys.FirstOrDefault(k =>
            k.Contains("LayerDependencyTests.cs", StringComparison.OrdinalIgnoreCase));
        archTestPath.ShouldNotBeNull();

        var content = _fs.ReadAllText(archTestPath);
        content.ShouldNotContain("ApiAssembly");
        content.ShouldNotContain("Domain_should_not_depend_on_Api");
        content.ShouldNotContain("Application_should_not_depend_on_Api");
        content.ShouldNotContain("Infrastructure_should_not_depend_on_Api");
    }

    [Fact]
    public async Task AddModule_with_no_endpoints_strips_api_from_module_class()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        var modulePath = _fs.AllFiles.Keys.FirstOrDefault(k =>
            k.Contains("CatalogModule.cs", StringComparison.OrdinalIgnoreCase));
        modulePath.ShouldNotBeNull();

        var content = _fs.ReadAllText(modulePath);
        content.ShouldNotContain(".Api.Endpoints");
        content.ShouldNotContain("MapCatalogEndpoints");
        content.ShouldNotContain("AddModuleOpenApi");
        content.ShouldNotContain(".Infrastructure.OpenApi;");
        content.ShouldContain("ConfigureEndpoints");
        content.ShouldContain("return endpoints;");
    }

    [Fact]
    public async Task AddModule_calls_dotnet_sln_add_for_each_project()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var slnAddCalls = _proc.Invocations
            .Where(i => i.Command == "dotnet" && i.Arguments.Contains("sln") && i.Arguments.Contains("add"))
            .ToList();

        // Should have calls for each csproj (5 src + 3 test = 8)
        slnAddCalls.Count.ShouldBe(8);
    }

    [Fact]
    public async Task AddModule_does_not_let_dotnet_sln_add_pull_in_referenced_projects()
    {
        // Regression: `dotnet sln add` defaults to --include-references true, which re-added the
        // BuildingBlocks projects under the first module's solution folder (duplicate entries).
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var slnAddCalls = _proc.Invocations
            .Where(i => i.Command == "dotnet" && i.Arguments.Contains("sln") && i.Arguments.Contains("add"))
            .ToList();

        slnAddCalls.ShouldNotBeEmpty();
        foreach (var call in slnAddCalls)
        {
            var args = call.Arguments.ToList();
            var flag = args.IndexOf("--include-references");
            flag.ShouldBeGreaterThanOrEqualTo(0);
            args[flag + 1].ShouldBe("false");
        }
    }

    [Fact]
    public async Task AddModule_module_name_containing_tests_substring_classifies_projects_correctly()
    {
        // A module named "Contests" contains "tests" as a substring (Con-TESTS). Classifying by
        // Contains("tests") over the *full absolute path* (which includes "...\Modules\Contests\...")
        // misfiles every src project into the /tests/ solution folder. Classification must come
        // from the template-relative output path's own "src"/"tests" first segment instead, which
        // has nothing to do with the module's name.
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Contests", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);

        // PathGuard.EnsureContained returns a path using the running OS's own separator
        // (Path.DirectorySeparatorChar), so the argument text itself is '/'-separated on Linux
        // and '\'-separated on Windows — compare separator-agnostically via PathText.Equals
        // rather than an exact-text Contains against one hardcoded literal form.
        var domainCsproj = @"C:\work\EShop\src\Modules\Contests\src\Contests.Domain\Contests.Domain.csproj";
        var domainSlnAdd = _proc.Invocations.Single(i => i.Arguments.Any(a => PathText.Equals(a, domainCsproj)));
        domainSlnAdd.Arguments.ShouldContain("/src/Modules/Contests/");

        var unitTestCsproj = @"C:\work\EShop\src\Modules\Contests\tests\Contests.Tests.Unit\Contests.Tests.Unit.csproj";
        var unitTestSlnAdd = _proc.Invocations.Single(i => i.Arguments.Any(a => PathText.Equals(a, unitTestCsproj)));
        unitTestSlnAdd.Arguments.ShouldContain("/tests/Modules/Contests/");
    }

    [Fact]
    public async Task AddModule_solution_checked_out_under_a_tests_named_directory_classifies_projects_correctly()
    {
        // The other scenario item 12 describes: the *solution root itself* sits under a
        // directory whose name contains "tests" — a raw Contains("tests") on the full absolute
        // path would misfile every src project across the whole solution, not just this module.
        _fs.SetCurrentDirectory(@"C:\work\integration-tests-repo\EShop");
        _fs.SeedFile(@"C:\work\integration-tests-repo\EShop\EShop.slnx", "<Solution></Solution>");
        _fs.SeedFile(@"C:\work\integration-tests-repo\EShop\src\EShop.WebApi\Program.cs", "// program");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync(
            "Catalog", @"C:\work\integration-tests-repo\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);
        var domainCsproj = @"C:\work\integration-tests-repo\EShop\src\Modules\Catalog\src\Catalog.Domain\Catalog.Domain.csproj";
        var domainSlnAdd = _proc.Invocations.Single(i => i.Arguments.Any(a => PathText.Equals(a, domainCsproj)));
        domainSlnAdd.Arguments.ShouldContain("/src/Modules/Catalog/");
    }

    [Fact]
    public async Task AddModule_runs_dotnet_restore()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        _proc.Invocations.ShouldContain(i => i.Command == "dotnet" && i.Arguments.Count == 1 && i.Arguments[0] == "restore");
    }

    [Fact]
    public async Task AddModule_returns_error_when_solution_not_found()
    {
        _fs.SetCurrentDirectory(@"C:\empty");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", null, noEndpoints: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("Could not find"));
    }

    [Fact]
    public async Task AddModule_returns_error_when_not_modulus_solution()
    {
        _fs.SetCurrentDirectory(@"C:\work\Other");
        _fs.SeedFile(@"C:\work\Other\Other.slnx", "<Solution />");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\Other\Other.slnx", noEndpoints: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("does not appear to be a Modulus solution"));
    }

    [Fact]
    public async Task AddModule_EndpointRegistration_documents_authorization_opt_in()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var content = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Endpoints\CatalogEndpointRegistration.cs");

        // The scaffold ships anonymous because Program.cs has no registered auth scheme;
        // calling .RequireAuthorization() without one would throw at first request. The
        // template documents the exact line to uncomment after wiring auth.
        content.ShouldContain("// SECURITY:");
        content.ShouldContain("RequireAuthorization()");
        content.ShouldContain("var group = app.MapGroup(\"/api/catalog\").WithGroupName(\"catalog\");");
    }

    [Fact]
    public async Task AddModule_GetSample_uses_sample_route_not_root()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var content = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Endpoints\GetSample.cs");
        content.ShouldContain("app.MapGet(\"/sample\"");
        content.ShouldNotContain("app.MapGet(\"/\",");
    }

    [Fact]
    public async Task AddModule_scaffolded_integration_test_targets_the_sample_route()
    {
        // H-CLI4: the module maps only /api/{module}/sample — a test hitting /api/{module}
        // itself 404s on a fresh `dotnet test`.
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var content = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Integration\CatalogEndpointTests.cs");
        content.ShouldContain("\"/api/catalog/sample\"");
        content.ShouldNotContain("\"/api/catalog\"");
    }

    [Fact]
    public async Task AddModule_with_no_endpoints_excludes_endpoint_test_file()
    {
        // H-CLI4: with --no-endpoints the module maps zero HTTP endpoints, so a test asserting
        // one returns 200 would be permanently red (or meaningless) out of the box.
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        _fs.AllFiles.Keys.ShouldNotContain(k => k.EndsWith("CatalogEndpointTests.cs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddModule_with_no_endpoints_still_includes_integration_test_base()
    {
        // Only the endpoint-specific test is excluded — the WebApplicationFactory harness base
        // class remains available for any integration tests the user adds later.
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\tests\Catalog.Tests.Integration\CatalogIntegrationTestBase.cs").ShouldBeTrue();
    }

    [Fact]
    public async Task AddModule_registers_a_module_keyed_unit_of_work()
    {
        // Regression: a plain AddScoped<IUnitOfWork> per module meant the last module's DbContext
        // was the only one ever saved; every other module's commands silently persisted nothing.
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var content = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\CatalogModule.cs");
        content.ShouldContain("using Modulus.Mediator;");
        content.ShouldContain("services.AddModuleUnitOfWork<CatalogDbContext>(global::EShop.Catalog.Application.AssemblyReference.Assembly);");
        content.ShouldNotContain("services.AddScoped<IUnitOfWork>(");
        content.ShouldNotContain("using EShop.BuildingBlocks.Application;");
    }

    // ── C2: host wiring — module discovery is compile-time over the host's referenced ────────
    // ── assemblies, so the .slnx entry alone never makes the host load the module.       ────

    [Fact]
    public async Task AddModule_adds_host_project_reference_to_module_infrastructure()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);
        var hostCsproj = _fs.ReadAllText(HostCsprojPath);
        hostCsproj.ShouldContain("..\\Modules\\Catalog\\src\\Catalog.Infrastructure\\Catalog.Infrastructure.csproj");
    }

    [Fact]
    public async Task AddModule_prints_host_wiring_in_summary_output()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        _console.Lines.ShouldContain(l =>
            l.Contains("Host wiring") && l.Contains("EShop.WebApi") && l.Contains("Catalog.Infrastructure"));
    }

    [Fact]
    public async Task AddModule_still_wires_host_reference_when_no_endpoints()
    {
        // The module's Infrastructure project (ConfigureServices, DI) exists regardless of
        // --no-endpoints — only the Api project is skipped — so the host still needs the
        // reference for the module's non-HTTP registrations to run.
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: true);

        var hostCsproj = _fs.ReadAllText(HostCsprojPath);
        hostCsproj.ShouldContain("Catalog.Infrastructure.csproj");
    }

    [Fact]
    public async Task AddModule_host_reference_is_idempotent_when_already_wired()
    {
        SeedModulusSolution();
        // Simulate a prior partially-completed run (or manual pre-wiring): the host already
        // references the module's Infrastructure project before add-module runs.
        var preWired = _fs.ReadAllText(HostCsprojPath).Replace(
            "</Project>",
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\Modules\\Catalog\\src\\Catalog.Infrastructure\\Catalog.Infrastructure.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>");
        _fs.SeedFile(HostCsprojPath, preWired);
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);
        var hostCsproj = _fs.ReadAllText(HostCsprojPath);
        CountOccurrences(hostCsproj, "Catalog.Infrastructure.csproj").ShouldBe(1);
        // Nothing new was added, so the summary must not claim it was.
        _console.Lines.ShouldNotContain(l => l.Contains("Host wiring"));
    }

    [Fact]
    public async Task AddModule_missing_host_csproj_warns_but_still_creates_module()
    {
        // A solution whose host project directory has Program.cs but no csproj (damaged, or a
        // shape this tool doesn't recognize) must not abort the whole scaffold — every module
        // file has already been written to disk by the point the host is wired.
        _fs.SetCurrentDirectory(@"C:\work\EShop");
        _fs.SeedFile(@"C:\work\EShop\EShop.slnx", "<Solution></Solution>");
        _fs.SeedFile(@"C:\work\EShop\src\EShop.WebApi\Program.cs", "// program");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\Catalog.Infrastructure.csproj").ShouldBeTrue();
        _console.ErrorLines.ShouldContain(l => l.Contains("Warning") && l.Contains("host project file"));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    // ── --dry-run ─────────────────────────────────────────────────

    [Fact]
    public async Task AddModule_dry_run_writes_no_files()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, dryRun: true);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Domain\Catalog.Domain.csproj").ShouldBeFalse();
    }

    [Fact]
    public async Task AddModule_dry_run_does_not_edit_host_csproj()
    {
        SeedModulusSolution();
        var handler = CreateHandler();
        var before = _fs.ReadAllText(HostCsprojPath);

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, dryRun: true);

        _fs.ReadAllText(HostCsprojPath).ShouldBe(before);
    }

    [Fact]
    public async Task AddModule_dry_run_runs_no_processes()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, dryRun: true);

        _proc.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddModule_dry_run_prints_planned_files_and_host_wiring()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, dryRun: true);

        _console.Lines.ShouldContain(l => l.Contains("Catalog.Domain.csproj"));
        _console.Lines.ShouldContain(l => l.Contains("EShop.WebApi.csproj") && l.Contains("Catalog.Infrastructure"));
    }

    // ── --no-restore ──────────────────────────────────────────────

    [Fact]
    public async Task AddModule_no_restore_skips_dotnet_restore()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, noRestore: true);

        _proc.Invocations.ShouldNotContain(i => i.Command == "dotnet" && i.Arguments.Contains("restore"));
    }

    [Fact]
    public async Task AddModule_no_restore_still_adds_projects_to_solution()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, noRestore: true);

        _proc.Invocations.ShouldContain(i => i.Command == "dotnet" && i.Arguments.Contains("sln"));
    }

    [Fact]
    public async Task AddModule_no_restore_reports_skipped_in_summary()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false, noRestore: true);

        _console.Lines.ShouldContain(l => l.Contains("Restore:") && l.Contains("Skipped"));
    }

    [Fact]
    public async Task AddModule_in_older_solution_keeps_endpoints_in_the_single_document()
    {
        SeedModulusSolution(moduleOpenApi: false);

        await CreateHandler().ExecuteAsync("Catalog", @"C:\work\EShop\EShop.slnx", noEndpoints: false);

        var module = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Infrastructure\CatalogModule.cs");
        module.ShouldNotContain("AddModuleOpenApi");
        module.ShouldNotContain(".Infrastructure.OpenApi;");
        module.ShouldContain("endpoints.MapCatalogEndpoints();");
        var endpoints = _fs.ReadAllText(@"C:\work\EShop\src\Modules\Catalog\src\Catalog.Api\Endpoints\CatalogEndpointRegistration.cs");
        endpoints.ShouldNotContain("WithGroupName");
        endpoints.ShouldContain("app.MapGroup(\"/api/catalog\");");
        _console.Lines.Count(line => line.Contains("single OpenAPI document")).ShouldBe(1);
    }

    private const string Web = @"C:\work\EShop\web";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FrontendListsOrCreatesFourFiles(bool preview)
    {
        SeedModulusSolution();
        _fs.SeedFile(Web + @"\kubb.config.ts", "");
        _fs.SeedFile(Web + @"\src\routes\__root.tsx", "custom");
        (await CreateHandler().ExecuteAsync("Catalog2Go", null, false, preview)).ShouldBe(0);
        _fs.ReadAllText(Web + @"\src\routes\__root.tsx").ShouldBe("custom");
        _fs.AllFiles.Keys.Count(path => path.Contains("catalog2go")).ShouldBe(preview ? 0 : 4);
        _console.Lines.Count(line => line.StartsWith("  create") && line.Contains("catalog2go")).ShouldBe(preview ? 4 : 0);
        _console.Lines.Count(line => line.StartsWith("  next")).ShouldBe(preview ? 3 : 0);
        foreach (var marker in new[] { "EShop.WebApi_catalog2go.json", "npm run codegen", "link to /catalog2go" })
            _console.Lines.ShouldContain(line => line.Contains(marker));
    }

    [Theory]
    [InlineData("Catalog", "--no-endpoints", true)]
    [InlineData("Catalog", "no contract", false, false)]
    [InlineData("_Internal", "ASCII")]
    [InlineData("Order_Processing", "ASCII")]
    [InlineData("Gr\u00f6\u00dfe", "ASCII")]
    [InlineData("Web3api", "lowercase")]
    [InlineData("Api", "API")]
    [InlineData("Bin", "Git")]
    [InlineData("Obj", "Git")]
    [InlineData("Healthz", "health")]
    [InlineData("Readyz", "health")]
    [InlineData("V1", "suffix")]
    [InlineData("SystemX", "discovery")]
    [InlineData("MicrosoftX", "discovery")]
    public async Task BackendOnlyExplainsWhy(string name, string reason, bool noEndpoints = false, bool documents = true)
    {
        SeedModulusSolution(documents);
        _fs.SeedFile(Web + @"\kubb.config.ts", "");
        (await CreateHandler().ExecuteAsync(name, null, noEndpoints)).ShouldBe(0);
        _fs.DirectoryExists(@"C:\work\EShop\src\Modules\" + name).ShouldBeTrue();
        _fs.DirectoryExists(Web + @"\src").ShouldBeFalse();
        _console.Lines.ShouldContain(line => line.StartsWith("Note:") && line.Contains(reason));
    }

    [Theory]
    [InlineData("modules", false, false)]
    [InlineData("routes", true, false)]
    [InlineData("routes", false, true)]
    [InlineData("modules", true, true)]
    public async Task ExistingFrontendFolderStopsAllWrites(string folder, bool noEndpoints, bool preview)
    {
        SeedModulusSolution();
        _fs.SeedFile(Web + @"\kubb.config.ts", "");
        _fs.SeedDirectory($@"{Web}\src\{folder}\catalog");
        var before = _fs.AllFiles.ToArray();
        (await CreateHandler().ExecuteAsync("Catalog", null, noEndpoints, preview)).ShouldBe(1);
        _fs.AllFiles.ToArray().ShouldBe(before);
        _proc.Invocations.ShouldBeEmpty();
        _console.ErrorLines.Single().Replace('\\', '/').ShouldContain($"/{folder}/catalog");
    }

    [Fact]
    public async Task UnrelatedWebFolderDoesNotBlockBackend()
    {
        SeedModulusSolution();
        _fs.SeedDirectory(Web + @"\src\modules\catalog");
        (await CreateHandler().ExecuteAsync("Catalog", null, false)).ShouldBe(0);
        _fs.AllFiles.Keys.ShouldNotContain(path => path.StartsWith(Web));
        _console.Lines.ShouldNotContain(line => line.Contains("frontend") || line.Contains("codegen"));
    }
}
