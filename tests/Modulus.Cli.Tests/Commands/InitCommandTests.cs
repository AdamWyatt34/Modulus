using System.CommandLine;
using Modulus.Cli.Commands;
using Modulus.Cli.Tests.Fakes;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Commands;

public class InitCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WebOptionControlsFrontendPreview(bool web)
    {
        var console = new FakeConsole();
        var root = new RootCommand { InitCommand.Create(new FakeFileSystem(), new FakeProcessRunner(), console) };
        var args = "init Shop --dry-run" + (web ? " --web" : "");
        (await root.Parse(args).InvokeAsync()).ShouldBe(0);
        foreach (var marker in new[] { "npm install", "npm run codegen", "kubb.config.ts" })
            console.Lines.Any(line => line.Contains(marker)).ShouldBe(web);
    }
}
