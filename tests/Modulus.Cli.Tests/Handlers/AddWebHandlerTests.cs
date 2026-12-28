using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;
using Modulus.Cli.Tests.Fakes;
using Modulus.Templates;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Handlers;

public class AddWebHandlerTests
{
    private const string Root = @"C:\work\Shop";
    private const string Web = Root + @"\web";
    private const string Host = Root + @"\src\Shop.WebApi\Program.cs";
    private const string Settings = Root + @"\src\Shop.WebApi\Properties\launchSettings.json";
    private const string Props = Root + @"\Directory.Packages.props";
    private const string App = Root + @"\aspire\Shop.AppHost\Program.cs";
    private const string Project = Root + @"\aspire\Shop.AppHost\Shop.AppHost.csproj";
    private const string Ci = Root + @"\.github\workflows\ci.yml";
    private const string Docker = Root + @"\Dockerfile";
    private readonly FakeFileSystem _fs = new();
    private readonly FakeConsole _console = new();
    private readonly FakeProcessRunner _runner = new();

    private AddWebHandler Handler => new(_fs, _runner, _console, new SolutionFinder(_fs));

    private static async Task Seed(FakeFileSystem fs, bool web = false, bool aspire = true,
        string transport = "rabbitmq", bool ci = true, bool docker = true)
    {
        var init = new InitHandler(fs, new FakeProcessRunner(), new FakeConsole());
        (await init.ExecuteAsync("Shop", @"C:\work", aspire, transport, true, noRestore: true,
            ci: ci ? "github" : null, includeDockerfile: docker, includeWeb: web)).ShouldBe(0);
        fs.SetCurrentDirectory(Root);
    }

    public static TheoryData<bool, string, bool, bool> Combinations()
    {
        var data = new TheoryData<bool, string, bool, bool>();
        foreach (var aspire in new[] { true, false })
            foreach (var transport in new[] { "inmemory", "rabbitmq", "azureservicebus" })
                foreach (var ci in new[] { true, false })
                    foreach (var docker in new[] { true, false })
                        data.Add(aspire, transport, ci, docker);
        return data;
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public async Task RetrofitMatchesInit(bool aspire, string transport, bool ci, bool docker)
    {
        var expected = new FakeFileSystem();
        await Seed(expected, true, aspire, transport, ci, docker);
        await Seed(_fs, false, aspire, transport, ci, docker);
        (await Handler.ExecuteAsync(null, noRestore: true)).ShouldBe(0);
        _fs.AllFiles.OrderBy(f => f.Key).ShouldBe(expected.AllFiles.OrderBy(f => f.Key));
        _runner.Invocations.ShouldBeEmpty();
        _runner.Lookups.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public async Task ExistingFilesKeepTheirEndings(string ending)
    {
        await Seed(_fs);
        var expected = new FakeFileSystem();
        await Seed(expected, true);
        foreach (var (path, content) in _fs.AllFiles.ToArray())
        {
            _fs.WriteAllText(path, content.ReplaceLineEndings(ending));
            expected.WriteAllText(path, expected.ReadAllText(path).ReplaceLineEndings(ending));
        }
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        _fs.AllFiles.OrderBy(f => f.Key).ShouldBe(expected.AllFiles.OrderBy(f => f.Key));
    }

    [Theory]
    [InlineData("solution", "solution file")]
    [InlineData("host", "Modulus solution")]
    [InlineData("file", "Move or rename")]
    [InlineData("folder", "Move or rename")]
    [InlineData("contracts", "4.1.0")]
    public async Task PreconditionsPreventAllEffects(string missing, string message)
    {
        await Seed(_fs);
        switch (missing)
        {
            case "solution": _fs.DeleteFile(Root + @"\Shop.slnx"); break;
            case "host": _fs.DeleteFile(Host); break;
            case "file": _fs.SeedFile(Web, "owned"); break;
            case "folder": _fs.SeedDirectory(Web + @"\src"); break;
            case "contracts": _fs.DeleteFile(Root + @"\src\BuildingBlocks.Infrastructure\OpenApi\ModuleOpenApiExtensions.cs"); break;
        }

        var before = _fs.AllFiles.ToArray();
        foreach (var preview in new[] { true, false })
        {
            _console.ErrorLines.Clear();
            (await Handler.ExecuteAsync(null, preview)).ShouldBe(1);
            _console.ErrorLines.Single().ShouldContain(message);
            _fs.AllFiles.ToArray().ShouldBe(before);
            _runner.Invocations.ShouldBeEmpty();
            _runner.Lookups.ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData(Host, "app.UseStaticFiles();")]
    [InlineData(App, "var web = other;")]
    [InlineData(App, null)]
    [InlineData(Props, "<Project />")]
    [InlineData(Project, null)]
    [InlineData(Ci, "run: npm test")]
    [InlineData(Docker, "FROM other AS web")]
    public async Task LeavesCustomizedFilesAndPrintsTheirBlocks(string path, string? content)
    {
        await Seed(_fs);
        if (content == null)
            _fs.DeleteFile(path);
        else
            _fs.WriteAllText(path, content);
        var before = _fs.AllFiles.ToDictionary();
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        var app = path is App or Project or Props;
        foreach (var file in new[] { Host, App, Project, Props, Ci, Docker })
        {
            if (file == path || (app && file is App or Project or Props))
                _fs.AllFiles.GetValueOrDefault(file).ShouldBe(before.GetValueOrDefault(file));
            else
                _fs.ReadAllText(file).ShouldNotBe(before[file]);
        }

        string[] blocks = path switch
        {
            Host => [WebWiring.StaticFiles, WebWiring.Fallbacks],
            Ci => [WebWiring.ContractCheck, WebWiring.NodeSteps],
            Docker => [WebWiring.NodeStage, WebWiring.CopyDist],
            _ => [WebWiring.JavaScriptReference, WebWiring.Vite, WebWiring.ProjectPrefix + WebWiring.ProjectCall("Shop"),
                WebWiring.JavaScriptVersion(path == Props ? "APPHOST_VERSION" : "13.6.5")],
        };
        foreach (var block in blocks)
            foreach (var line in block.ReplaceLineEndings("\n").Split('\n'))
                _console.Lines.ShouldContain("    " + line);
        _console.Lines.Any(line => line.Contains("with APPHOST_VERSION replaced by that version")).ShouldBe(path == Props);
        _console.Lines.Count(line => line.Contains("was left alone")).ShouldBe(1);
        _runner.Invocations.Any(call => call.Command == "dotnet").ShouldBe(!app);
    }

    [Fact]
    public async Task UsesExistingVersionAndLeavesExistingContentAlone()
    {
        await Seed(_fs);
        _fs.SeedDirectory(Web);
        _fs.SeedDirectory(Root + @"\src\Shop.WebApi\wwwroot");
        _fs.SeedDirectory(Root + @"\src\Modules\Catalog");
        _fs.WriteAllText(Props, _fs.ReadAllText(Props).Replace("13.6.5", "13.4.6"));
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        _fs.ReadAllText(Props).ShouldContain(WebWiring.JavaScriptVersion("13.4.6"));
        _fs.FileExists(Root + @"\src\Shop.WebApi\wwwroot\.gitkeep").ShouldBeFalse();
        _fs.DirectoryExists(Web + @"\src\modules\catalog").ShouldBeFalse();
        _console.Lines.ShouldNotContain(line => line.StartsWith("Note:"));
    }

    [Theory]
    [InlineData(false, @"images\logo.png", false, true)]
    [InlineData(true, @"images\logo.png", false, true)]
    [InlineData(false, null, false, false)]
    [InlineData(false, ".gitkeep", false, false)]
    [InlineData(false, @"images\logo.png", true, false)]
    public async Task WarnsOnlyWhenEnablingPublicAccessToExistingFiles(bool dryRun, string? file, bool leaveHost, bool warn)
    {
        await Seed(_fs);
        if (file != null)
            _fs.SeedFile(Root + @"\src\Shop.WebApi\wwwroot\" + file, "");
        if (leaveHost)
            _fs.WriteAllText(Host, "app.UseStaticFiles();");

        (await Handler.ExecuteAsync(null, dryRun)).ShouldBe(0);
        const string note = "Note: src/Shop.WebApi/wwwroot already holds files. Once static files are served, anyone can download them without logging in.";
        _console.Lines.Count(line => line == note).ShouldBe(warn ? 1 : 0);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5000")]
    [InlineData("http://*:5000")]
    [InlineData("http://+:5000")]
    [InlineData("http://[::]:5000")]
    [InlineData("http://127.0.0.1:5000")]
    public async Task AddressesReachableOnLocalhostNeedNoPortNote(string url)
    {
        await Seed(_fs);
        _fs.WriteAllText(Settings, url);
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        _console.Lines.ShouldNotContain(line => line.Contains("does not listen"));
    }

    [Theory]
    [InlineData("http://localhost:50001")]
    [InlineData("http://localhost:7100")]
    [InlineData("https://localhost:7100")]
    public async Task WarnsAboutRootAndPortButStillEditsHost(string url)
    {
        await Seed(_fs);
        _fs.WriteAllText(Host, _fs.ReadAllText(Host) + "\napp.MapGet( \"/\" , () => 1);");
        _fs.WriteAllText(Settings, url);
        await Handler.ExecuteAsync(null);
        _fs.ReadAllText(Host).ShouldContain(WebWiring.StaticFiles);
        _console.Lines.ShouldContain(line => line.Contains("maps its own '/'"));
        _console.Lines.ShouldContain(line => line.Contains("does not listen") &&
            line.Contains(url.StartsWith("https") ? "no http://" : url));
    }

    [Fact]
    public async Task PreviewLeavesAllAspireFilesAndOmitsRestoreWhenViteAlreadyExists()
    {
        await Seed(_fs);
        _fs.WriteAllText(App, "builder.AddViteApp(\"client\", \"../../client\");\n" + _fs.ReadAllText(App));
        (await Handler.ExecuteAsync(null, dryRun: true)).ShouldBe(0);

        const string reason = @"aspire\Shop.AppHost\Program.cs was left alone";
        var lines = _console.Lines.Select(line => line.Replace("/", @"\")).ToList();
        lines.ShouldContain($"  leave   {Props}  -- {reason}");
        lines.ShouldContain($"  leave   {Project}  -- {reason}");
        lines.ShouldContain($"  leave   {App}  -- it already adds a Vite app or uses the name 'web' or 'webapi'");
        _console.Lines.ShouldNotContain(line => line.StartsWith("  run     dotnet restore"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewPlansAllChangesWithoutSideEffects(bool skip)
    {
        await Seed(_fs);
        _fs.WriteAllText(Ci, "run: npm test");
        var before = _fs.AllFiles.ToArray();
        (await Handler.ExecuteAsync(null, true, skip)).ShouldBe(0);
        _fs.AllFiles.ToArray().ShouldBe(before);
        _runner.Lookups.ShouldBeEmpty();
        _runner.Invocations.ShouldBeEmpty();
        _console.Lines.Count(line => line.StartsWith("  create ")).ShouldBe(22);
        _console.Lines.Count(line => line.StartsWith("  edit ")).ShouldBe(5);
        _console.Lines.Single(line => line.StartsWith("  leave ")).ShouldContain("ci.yml");
        _console.Lines.Count(line => line.StartsWith("  run ")).ShouldBe(skip ? 0 : 3);
        _console.Lines.Any(line => line.StartsWith("  skip ")).ShouldBe(skip);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RunsOnlyApplicableCommandsInOrder(bool aspire, bool missing)
    {
        await Seed(_fs, aspire: aspire);
        if (missing)
            _runner.Missing.Add("npm");
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        var expected = new List<string>();
        if (aspire)
            expected.Add("dotnet restore");
        if (!missing)
            expected.AddRange(["npm install", "npm run codegen"]);
        _runner.Invocations.Select(call => call.Command + " " + string.Join(' ', call.Arguments)).ShouldBe(expected);
        foreach (var call in _runner.Invocations)
            call.WorkingDirectory.Replace('/', '\\').ShouldBe(call.Command == "npm" ? Web : Root);
        _console.Lines.Any(line => line.Contains("Restore:")).ShouldBe(aspire);
    }

    [Fact]
    public async Task RemovingPartialFrontendAllowsCompletionAndIdempotentRetry()
    {
        await Seed(_fs);
        _fs.FailWriteAt = App;
        await Should.ThrowAsync<IOException>(() => Handler.ExecuteAsync(null));
        _runner.Invocations.ShouldBeEmpty();
        _fs.FailWriteAt = null;
        _fs.DeleteDirectory(Web, true);
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        var expected = new FakeFileSystem();
        await Seed(expected, true);
        _fs.AllFiles.OrderBy(f => f.Key).ShouldBe(expected.AllFiles.OrderBy(f => f.Key));

        (await Handler.ExecuteAsync(null)).ShouldBe(1);
        _fs.DeleteDirectory(Web, true);
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        _console.Lines.Count(line => line.Contains("Already wired")).ShouldBe(4);
        _fs.AllFiles.OrderBy(f => f.Key).ShouldBe(expected.AllFiles.OrderBy(f => f.Key));
    }

    [Fact]
    public async Task ProcessFailuresLeaveTheFrontendAndPrintRecoverySteps()
    {
        await Seed(_fs);
        _runner.FailToStart = "dotnet";
        _runner.ExitCodeOverrides["npm install"] = 1;
        (await Handler.ExecuteAsync(null)).ShouldBe(0);
        _fs.FileExists(Web + @"\package.json").ShouldBeTrue();
        _console.Lines.ShouldContain("  Restore: Failed (could not start)");
        _console.Lines.ShouldContain("  Frontend: Failed (npm install, exit code 1)");
        _console.Lines.ShouldContain(line => line.Contains("then 'npm install', 'npm run codegen'"));
    }
}
