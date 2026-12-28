using System.Xml.Linq;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Modulus.Cli.Tests.Fakes;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Handlers;

public class RemoveModuleHandlerTests
{
    private readonly FakeFileSystem _fs = new();
    private readonly FakeProcessRunner _proc = new();
    private readonly FakeConsole _console = new();

    private const string Slnx = @"C:\work\EShop\EShop.slnx";
    private const string ModuleRoot = @"C:\work\EShop\src\Modules\Catalog";
    private const string HostCsprojPath = @"C:\work\EShop\src\EShop.WebApi\EShop.WebApi.csproj";

    private RemoveModuleHandler CreateHandler()
    {
        var solutionFinder = new SolutionFinder(_fs);
        return new RemoveModuleHandler(_fs, _proc, _console, solutionFinder);
    }

    private void SeedModulusSolution()
    {
        _fs.SetCurrentDirectory(@"C:\work\EShop");
        _fs.SeedFile(Slnx, "<Solution></Solution>");
        _fs.SeedFile(@"C:\work\EShop\src\EShop.WebApi\Program.cs", "// program");
    }

    /// <summary>
    /// Seeds the host WebApi csproj the way `add-module` (post-C2) would have left it: a
    /// ProjectReference into the target module's Infrastructure project, alongside an unrelated
    /// reference that must survive the removal untouched.
    /// </summary>
    private void SeedHostCsprojReferencingCatalog()
    {
        _fs.SeedFile(HostCsprojPath,
            "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\BuildingBlocks.Application\\BuildingBlocks.Application.csproj\" />\n" +
            "    <ProjectReference Include=\"..\\Modules\\Catalog\\src\\Catalog.Infrastructure\\Catalog.Infrastructure.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
    }

    private void SeedCatalogModule()
    {
        _fs.SeedFile(
            $@"{ModuleRoot}\src\Catalog.Domain\Catalog.Domain.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        _fs.SeedFile(
            $@"{ModuleRoot}\src\Catalog.Application\Catalog.Application.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        _fs.SeedFile(
            $@"{ModuleRoot}\src\Catalog.Infrastructure\Catalog.Infrastructure.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        _fs.SeedFile(
            $@"{ModuleRoot}\src\Catalog.Integration\Catalog.Integration.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        _fs.SeedFile(
            $@"{ModuleRoot}\tests\Catalog.Tests.Unit\Catalog.Tests.Unit.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    [InlineData("\r\r\n")]
    [InlineData("\r\n", "<!-- stray\rreturn -->")]
    [InlineData("\n", "<!DOCTYPE Project>")]
    public void RemoveReference_PreservesOtherElementsAndLineEndings(string newline, string prefix = "")
    {
        const string other = """<ProjectReference Include="BackOrders.csproj" />""";
        const string orders = """<ProjectReference Include="Orders.csproj" />""";
        var before = $"{prefix}<Project><ItemGroup>{newline}  <!-- keep -->{newline}";
        var after = $"  {other}{newline}</ItemGroup></Project>{newline}";
        var wrapped = $"<ProjectReference{newline}    Include=\"Orders.csproj\" Condition=\"'a/>' != 'b'\" />";
        var withChildren = $"<ProjectReference Include=\"Orders.csproj\">{newline}    <PrivateAssets>all</PrivateAssets>{newline}  </ProjectReference>";

        foreach (var reference in new[] { $"  {wrapped}{newline}", $"  {withChildren}{newline}", orders })
        {
            var xml = before + reference + after;
            ProjectReferenceEditor.HasReferenceTo(xml, "Orders.csproj").ShouldBeTrue();
            var result = ProjectReferenceEditor.RemoveReference(xml, "Orders.csproj", out var removed);

            removed.ShouldBeTrue();
            var blankLine = newline == "\r\r\n" && reference != orders ? "\r\n" : "";
            result.ShouldBe(before + blankLine + after);
            XDocument.Parse(result).Descendants("ProjectReference").Single().Attribute("Include")!.Value.ShouldBe("BackOrders.csproj");
        }
    }

    [Fact]
    public async Task RemoveModule_dry_run_by_default_lists_actions_and_deletes_nothing()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: false, force: false);

        result.ShouldBe(0);
        _fs.DirectoryExists(ModuleRoot).ShouldBeTrue();
        _fs.FileExists($@"{ModuleRoot}\src\Catalog.Domain\Catalog.Domain.csproj").ShouldBeTrue();
        _proc.Invocations.ShouldBeEmpty();
        _console.Lines.ShouldContain(l => l.Contains("Dry run"));
        _console.Lines.ShouldContain(l => l.Contains("--confirm to apply"));
        _console.Lines.ShouldNotContain(l => l.Contains("Delete file:"));
    }

    [Fact]
    public async Task RemoveModule_dry_run_lists_each_csproj_and_the_directory()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", Slnx, confirm: false, force: false);

        _console.Lines.ShouldContain(l => l.Contains("Catalog.Domain.csproj"));
        _console.Lines.ShouldContain(l => l.Contains("Catalog.Application.csproj"));
        _console.Lines.ShouldContain(l => l.Contains("Catalog.Infrastructure.csproj"));
        _console.Lines.ShouldContain(l => l.Contains("Catalog.Integration.csproj"));
        _console.Lines.ShouldContain(l => l.Contains("Catalog.Tests.Unit.csproj"));
        _console.Lines.ShouldContain(l => l.Contains(ModuleRoot));
    }

    [Fact]
    public async Task RemoveModule_with_confirm_removes_slnx_entries_for_each_project()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(0);

        var slnRemoveCalls = _proc.Invocations
            .Where(i => i.Command == "dotnet" && i.Arguments.Contains("sln") && i.Arguments.Contains("remove"))
            .ToList();

        slnRemoveCalls.Count.ShouldBe(5);
    }

    [Fact]
    public async Task RemoveModule_with_confirm_deletes_module_directory()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        _fs.DirectoryExists(ModuleRoot).ShouldBeFalse();
        _fs.FileExists($@"{ModuleRoot}\src\Catalog.Domain\Catalog.Domain.csproj").ShouldBeFalse();
        _fs.FileExists($@"{ModuleRoot}\tests\Catalog.Tests.Unit\Catalog.Tests.Unit.csproj").ShouldBeFalse();
    }

    [Fact]
    public async Task RemoveModule_with_confirm_prints_success_summary()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        _console.SuccessLines.ShouldContain(l => l.Contains("removed successfully"));
    }

    [Fact]
    public async Task RemoveModule_rejects_invalid_csharp_identifier()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("123Bad", Slnx, confirm: false, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("123Bad"));
    }

    [Fact]
    public async Task RemoveModule_returns_error_when_module_does_not_exist()
    {
        SeedModulusSolution();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Nonexistent", Slnx, confirm: false, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("was not found"));
    }

    [Fact]
    public async Task RemoveModule_returns_error_when_solution_not_found()
    {
        _fs.SetCurrentDirectory(@"C:\empty");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", null, confirm: false, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("Could not find"));
    }

    [Fact]
    public async Task RemoveModule_returns_error_when_not_modulus_solution()
    {
        _fs.SetCurrentDirectory(@"C:\work\Other");
        _fs.SeedFile(@"C:\work\Other\Other.slnx", "<Solution />");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", @"C:\work\Other\Other.slnx", confirm: false, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("does not appear to be a Modulus solution"));
    }

    [Fact]
    public async Task RemoveModule_cross_module_reference_without_force_fails_and_deletes_nothing()
    {
        SeedModulusSolution();
        SeedCatalogModule();

        // Shipping module references Catalog.Integration
        _fs.SeedFile(
            @"C:\work\EShop\src\Modules\Shipping\src\Shipping.Infrastructure\Shipping.Infrastructure.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\..\\..\\Catalog\\src\\Catalog.Integration\\Catalog.Integration.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");

        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("still referenced"));
        _console.ErrorLines.ShouldContain(l => l.Contains("Shipping") && l.Contains("Shipping.Infrastructure.csproj"));
        _fs.DirectoryExists(ModuleRoot).ShouldBeTrue();
        _proc.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task RemoveModule_cross_module_reference_with_force_proceeds()
    {
        SeedModulusSolution();
        SeedCatalogModule();

        _fs.SeedFile(
            @"C:\work\EShop\src\Modules\Shipping\src\Shipping.Infrastructure\Shipping.Infrastructure.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\..\\..\\Catalog\\src\\Catalog.Integration\\Catalog.Integration.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");

        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: true);

        result.ShouldBe(0);
        _fs.DirectoryExists(ModuleRoot).ShouldBeFalse();
        _console.Lines.ShouldContain(l => l.Contains("Warning"));
        _console.Lines.ShouldContain(l => l.Contains("Shipping") && l.Contains("Shipping.Infrastructure.csproj"));
    }

    [Fact]
    public async Task RemoveModule_dry_run_with_cross_module_reference_reports_but_does_not_fail()
    {
        SeedModulusSolution();
        SeedCatalogModule();

        _fs.SeedFile(
            @"C:\work\EShop\src\Modules\Shipping\src\Shipping.Infrastructure\Shipping.Infrastructure.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\..\\..\\Catalog\\src\\Catalog.Integration\\Catalog.Integration.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");

        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: false, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("still referenced"));
        _fs.DirectoryExists(ModuleRoot).ShouldBeTrue();
    }

    [Fact]
    public async Task RemoveModule_deletion_path_stays_within_solution_root()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var handler = CreateHandler();

        // PathGuard.EnsureContained is exercised internally; a well-formed module name cannot
        // escape the solution root, so this asserts the resolved directory is the expected one.
        await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        _fs.AllFiles.Keys.ShouldNotContain(k => k.Contains(".."));
    }

    // ── C2 / H-CLI1: host wiring is cleaned up on removal ────────────────────────────────

    [Fact]
    public async Task RemoveModule_with_confirm_removes_host_project_reference()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        SeedHostCsprojReferencingCatalog();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(0);
        var hostCsproj = _fs.ReadAllText(HostCsprojPath);
        hostCsproj.ShouldNotContain("Catalog.Infrastructure.csproj");
        hostCsproj.ShouldContain("BuildingBlocks.Application.csproj");
    }

    [Fact]
    public async Task RemoveModule_with_confirm_prints_host_reference_removed()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        SeedHostCsprojReferencingCatalog();
        var handler = CreateHandler();

        await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        _console.Lines.ShouldContain(l =>
            l.Contains("Removed project reference") && l.Contains("EShop.WebApi") && l.Contains("Catalog.Infrastructure"));
    }

    [Fact]
    public async Task RemoveModule_dry_run_previews_host_reference_removal_without_mutating()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        SeedHostCsprojReferencingCatalog();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: false, force: false);

        result.ShouldBe(0);
        _console.Lines.ShouldContain(l => l.Contains("Remove project reference") && l.Contains("Catalog.Infrastructure"));
        _fs.ReadAllText(HostCsprojPath).ShouldContain("Catalog.Infrastructure.csproj");
    }

    [Fact]
    public async Task RemoveModule_host_reference_alone_does_not_require_force()
    {
        // The host reference is machinery add-module wired; it must not be treated as a
        // --force-gated "still referenced" dependency the way a sibling module's is.
        SeedModulusSolution();
        SeedCatalogModule();
        SeedHostCsprojReferencingCatalog();
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(0);
        _console.ErrorLines.ShouldNotContain(l => l.Contains("still referenced"));
    }

    [Fact]
    public async Task RemoveModule_without_host_reference_succeeds_without_mentioning_it()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        // No host csproj seeded at all — must degrade gracefully, not throw.
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(0);
        _console.Lines.ShouldNotContain(l => l.Contains("Removed project reference"));
    }

    [Fact]
    public async Task RemoveModule_host_reference_removal_is_idempotent_when_already_absent()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        // Host csproj exists but does not reference Catalog — e.g. a --no-endpoints module the
        // host wiring failed for. Removal must not error trying to "un-wire" a reference that
        // was never there.
        _fs.SeedFile(HostCsprojPath,
            "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\BuildingBlocks.Application\\BuildingBlocks.Application.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(0);
        _console.Lines.ShouldNotContain(l => l.Contains("Removed project reference"));
        _fs.ReadAllText(HostCsprojPath).ShouldContain("BuildingBlocks.Application.csproj");
    }

    // ── H-CLI1: blocking scan now covers the host + non-module projects ──────────────────

    [Fact]
    public async Task RemoveModule_blocks_when_root_level_test_project_references_module()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        var rootTestCsproj = @"C:\work\EShop\tests\EShop.Tests.Integration\EShop.Tests.Integration.csproj";
        _fs.SeedFile(
            rootTestCsproj,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\..\\src\\Modules\\Catalog\\src\\Catalog.Api\\Catalog.Api.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("still referenced"));
        // The printed line is "{referencing project} -> {its own csproj path}" — it identifies who
        // references the module being removed, not the specific target path inside that project.
        _console.ErrorLines.ShouldContain(l => l.Contains("EShop.Tests.Integration") && l.Contains("EShop.Tests.Integration.csproj"));
        _fs.DirectoryExists(ModuleRoot).ShouldBeTrue();
    }

    [Fact]
    public async Task RemoveModule_blocks_when_buildingblocks_project_references_module()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        _fs.SeedFile(
            @"C:\work\EShop\src\BuildingBlocks.Infrastructure\BuildingBlocks.Infrastructure.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\Modules\\Catalog\\src\\Catalog.Integration\\Catalog.Integration.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l =>
            l.Contains("BuildingBlocks.Infrastructure") && l.Contains("BuildingBlocks.Infrastructure.csproj"));
    }

    [Fact]
    public async Task RemoveModule_root_level_reference_with_force_proceeds_and_is_left_dangling()
    {
        // Unlike the host's own registration reference, a hand-authored reference elsewhere in
        // the solution is not auto-fixed — it is the user's dependency to resolve, exactly like
        // the existing sibling-module --force behavior.
        SeedModulusSolution();
        SeedCatalogModule();
        var rootTestCsproj = @"C:\work\EShop\tests\EShop.Tests.Integration\EShop.Tests.Integration.csproj";
        _fs.SeedFile(
            rootTestCsproj,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\..\\src\\Modules\\Catalog\\src\\Catalog.Api\\Catalog.Api.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: true);

        result.ShouldBe(0);
        _fs.ReadAllText(rootTestCsproj).ShouldContain("Catalog.Api.csproj");
    }

    [Fact]
    public async Task RemoveModule_previews_then_deletes_the_document_before_the_directory()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        const string document = @"C:\work\EShop\openapi\EShop.WebApi_catalog.json";
        _fs.SeedFile(document, "{}");
        var handler = CreateHandler();

        (await handler.ExecuteAsync("Catalog", Slnx, confirm: false, force: false)).ShouldBe(0);
        _console.Lines.ShouldContain(line => line.Replace('/', '\\') == $"  Delete file: {document}");
        _fs.Deletions.ShouldBeEmpty();
        _fs.FileExists(document).ShouldBeTrue();

        (await handler.ExecuteAsync("Catalog", Slnx, confirm: true, force: false)).ShouldBe(0);
        _fs.FileExists(document).ShouldBeFalse();
        _fs.Deletions.ShouldBe(new[] { _fs.GetFullPath(document), _fs.GetFullPath(ModuleRoot) });
    }

    [Fact]
    public async Task RemoveModule_keeps_other_documents_and_references_with_the_same_suffix()
    {
        SeedModulusSolution();
        SeedCatalogModule();
        _fs.SeedFile(@"C:\work\EShop\src\Modules\Orders\src\Orders.Infrastructure\Orders.Infrastructure.csproj", "<Project />");
        const string prefix = @"C:\work\EShop\openapi\EShop.WebApi_";
        foreach (var name in new[] { "orders", "backorders", "back_orders", "catalog" })
            _fs.SeedFile(prefix + name + ".json", "{}");
        _fs.SeedFile(HostCsprojPath, """
            <Project>
              <ItemGroup>
                <ProjectReference Include="..\Orders.Infrastructure.csproj" />
                <ProjectReference Include="..\BackOrders.Infrastructure.csproj" />
                <ProjectReference Include="../Back_Orders.Infrastructure.csproj" />
              </ItemGroup>
            </Project>
            """);

        (await CreateHandler().ExecuteAsync("Orders", Slnx, confirm: true, force: false)).ShouldBe(0);

        _fs.FileExists(prefix + "orders.json").ShouldBeFalse();
        foreach (var name in new[] { "backorders", "back_orders", "catalog" })
            _fs.FileExists(prefix + name + ".json").ShouldBeTrue();
        var host = _fs.ReadAllText(HostCsprojPath);
        ProjectReferenceEditor.HasReferenceTo(host, "Orders.Infrastructure.csproj").ShouldBeFalse();
        ProjectReferenceEditor.HasReferenceTo(host, "BackOrders.Infrastructure.csproj").ShouldBeTrue();
        ProjectReferenceEditor.HasReferenceTo(host, "Back_Orders.Infrastructure.csproj").ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OnlyKubbSolutionsRemoveFrontendBeforeBackend(bool web, bool confirm)
    {
        SeedModulusSolution();
        _fs.SeedDirectory(ModuleRoot);
        const string root = @"C:\work\EShop\web";
        if (web)
            _fs.SeedFile(root + @"\kubb.config.ts", "");
        _fs.SeedFile(root + @"\src\routes\__root.tsx", "custom");
        string[] paths = [root + @"\src\modules\catalog", root + @"\src\routes\catalog"];
        foreach (var path in paths)
            _fs.SeedFile(path + @"\index.ts", "");
        (await CreateHandler().ExecuteAsync("Catalog", null, confirm, false)).ShouldBe(0);
        foreach (var path in paths)
        {
            _fs.DirectoryExists(path).ShouldBe(!(web && confirm));
            _console.Lines.Any(line => line.StartsWith("  Delete directory:") &&
                line.Replace('/', '\\').EndsWith(path)).ShouldBe(web && !confirm);
        }
        if (web && confirm)
            _fs.Deletions.ShouldBe(new[] { paths[0], paths[1], ModuleRoot });
        foreach (var marker in new[] { "npm run codegen", "__root.tsx", "@/modules/catalog" })
            _console.Lines.Any(line => line.Contains(marker)).ShouldBe(web && confirm);
        _fs.ReadAllText(root + @"\src\routes\__root.tsx").ShouldBe("custom");
    }
}
