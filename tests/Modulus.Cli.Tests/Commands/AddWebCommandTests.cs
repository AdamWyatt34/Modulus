using System.CommandLine;
using Modulus.Cli.Commands;
using Modulus.Cli.Tests.Fakes;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Commands;

public class AddWebCommandTests
{
    [Fact]
    public async Task PreviewPassesNoRestoreToHandler()
    {
        var fs = new FakeFileSystem();
        var console = new FakeConsole();
        fs.SetCurrentDirectory(@"C:\Shop");
        fs.SeedFile(@"C:\Shop\Shop.slnx", "");
        fs.SeedFile(@"C:\Shop\src\Shop.WebApi\Program.cs", "");
        fs.SeedFile(@"C:\Shop\src\BuildingBlocks.Infrastructure\OpenApi\ModuleOpenApiExtensions.cs", "");
        var root = new RootCommand { AddWebCommand.Create(fs, new FakeProcessRunner(), console) };
        (await root.Parse("add-web --dry-run --no-restore").InvokeAsync()).ShouldBe(0);
        console.Lines.ShouldContain("  skip    dotnet restore / npm install / npm run codegen  (--no-restore)");
    }

    [Theory]
    [InlineData("--solution")]
    [InlineData("-s")]
    public async Task ExplicitSolutionPreviewsFrontend(string option)
    {
        var fs = new FakeFileSystem();
        var console = new FakeConsole();
        fs.SeedFile(@"C:\Shop\Shop.slnx", "");
        fs.SeedFile(@"C:\Shop\src\Shop.WebApi\Program.cs", "");
        fs.SeedFile(@"C:\Shop\src\BuildingBlocks.Infrastructure\OpenApi\ModuleOpenApiExtensions.cs", "");
        var root = new RootCommand { AddWebCommand.Create(fs, new FakeProcessRunner(), console) };
        string[] args = ["add-web", "--dry-run", option, @"C:\Shop\Shop.slnx"];
        (await root.Parse(args).InvokeAsync()).ShouldBe(0);
        console.Lines.First().ShouldStartWith("Dry run");
    }
}
