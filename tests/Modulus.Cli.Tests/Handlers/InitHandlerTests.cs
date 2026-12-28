using Modulus.Cli.Handlers;
using Modulus.Cli.Tests.Fakes;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Handlers;

public class InitHandlerTests
{
    private readonly FakeFileSystem _fs = new();
    private readonly FakeProcessRunner _proc = new();
    private readonly FakeConsole _console = new();

    private InitHandler CreateHandler() => new(_fs, _proc, _console);

    [Fact]
    public async Task Init_creates_all_expected_files()
    {
        _fs.SetCurrentDirectory(@"C:\work");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        result.ShouldBe(0);

        // Verify key files were created
        _fs.FileExists(@"C:\work\EShop\Directory.Build.props").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\Directory.Packages.props").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\.editorconfig").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\.gitignore").ShouldBeTrue();
        _fs.ReadAllText(@"C:\work\EShop\.gitattributes").Trim().ShouldBe("openapi/*.json linguist-generated text eol=lf");
        _fs.FileExists(@"C:\work\EShop\openapi\.gitkeep").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\EShop.slnx").ShouldBeTrue();

        // BuildingBlocks
        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Domain\BuildingBlocks.Domain.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Application\BuildingBlocks.Application.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Infrastructure\BuildingBlocks.Infrastructure.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Integration\BuildingBlocks.Integration.csproj").ShouldBeTrue();

        // WebApi / Host
        _fs.FileExists(@"C:\work\EShop\src\EShop.WebApi\EShop.WebApi.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\EShop.WebApi\Program.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\src\EShop.WebApi\appsettings.json").ShouldBeTrue();

        // Tests
        _fs.FileExists(@"C:\work\EShop\tests\EShop.Tests.Common\EShop.Tests.Common.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\tests\EShop.Tests.Architecture\EShop.Tests.Architecture.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\tests\EShop.Tests.Integration\EShop.Tests.Integration.csproj").ShouldBeTrue();
    }

    [Fact]
    public async Task Init_with_aspire_includes_aspire_projects()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: true, "inmemory", noGit: true);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\aspire\EShop.AppHost\EShop.AppHost.csproj").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\aspire\EShop.AppHost\Program.cs").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\aspire\EShop.ServiceDefaults\EShop.ServiceDefaults.csproj").ShouldBeTrue();

        // Verify .slnx includes aspire entries
        var slnxContent = _fs.ReadAllText(@"C:\work\EShop\EShop.slnx");
        slnxContent.ShouldContain("AppHost");
        slnxContent.ShouldContain("ServiceDefaults");
    }

    [Fact]
    public async Task Init_aspire_with_rabbitmq_adds_broker_resource_to_apphost()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: true, "rabbitmq", noGit: true);

        result.ShouldBe(0);

        var appHostProgram = _fs.ReadAllText(@"C:\work\EShop\aspire\EShop.AppHost\Program.cs");
        appHostProgram.ShouldContain("builder.AddRabbitMQ(\"messaging\")");
        appHostProgram.ShouldContain(".WithReference(rabbitmq)");
        appHostProgram.ShouldContain(".WaitFor(rabbitmq)");

        var appHostCsproj = _fs.ReadAllText(@"C:\work\EShop\aspire\EShop.AppHost\EShop.AppHost.csproj");
        appHostCsproj.ShouldContain("Aspire.Hosting.RabbitMQ");
    }

    [Fact]
    public async Task Init_aspire_with_inmemory_has_no_broker_resource()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: true, "inmemory", noGit: true);

        var appHostProgram = _fs.ReadAllText(@"C:\work\EShop\aspire\EShop.AppHost\Program.cs");
        appHostProgram.ShouldNotContain("AddRabbitMQ");

        var appHostCsproj = _fs.ReadAllText(@"C:\work\EShop\aspire\EShop.AppHost\EShop.AppHost.csproj");
        appHostCsproj.ShouldNotContain("Aspire.Hosting.RabbitMQ");
    }

    [Fact]
    public async Task Init_aspire_with_azureservicebus_has_no_local_broker_resource()
    {
        // Azure Service Bus is an external cloud resource; the AppHost provisions nothing locally.
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: true, "azureservicebus", noGit: true);

        var appHostProgram = _fs.ReadAllText(@"C:\work\EShop\aspire\EShop.AppHost\Program.cs");
        appHostProgram.ShouldNotContain("AddRabbitMQ");
    }

    [Fact]
    public async Task Init_without_aspire_excludes_aspire_projects()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        result.ShouldBe(0);

        var hasAspire = _fs.AllFiles.Keys.Any(k => k.Contains("AppHost", StringComparison.OrdinalIgnoreCase));
        hasAspire.ShouldBeFalse();
    }

    [Fact]
    public async Task Init_with_rabbitmq_transport_adds_messaging_config()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "rabbitmq", noGit: true);

        var appSettings = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\appsettings.json");
        appSettings.ShouldContain("Messaging");
        appSettings.ShouldContain("RabbitMq");
        appSettings.ShouldContain("ConnectionString");
    }

    [Fact]
    public async Task Init_with_inmemory_transport_omits_messaging_connection_string()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var appSettings = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\appsettings.json");
        appSettings.ShouldContain("InMemory");
        // The Messaging section should not have a ConnectionString (but the DB ConnectionStrings section is fine)
        var messagingIndex = appSettings.IndexOf("Messaging", StringComparison.Ordinal);
        var messagingSection = appSettings[messagingIndex..];
        messagingSection.ShouldNotContain("ConnectionString");
    }

    [Fact]
    public async Task Init_runs_dotnet_restore()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        _proc.Invocations.ShouldContain(i => i.Command == "dotnet" && i.Arguments.Count == 1 && i.Arguments[0] == "restore");
    }

    [Fact]
    public async Task Init_runs_git_init_and_commit_by_default()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: false);

        _proc.Invocations.ShouldContain(i => i.Command == "git" && i.Arguments.Count == 1 && i.Arguments[0] == "init");
        _proc.Invocations.ShouldContain(i => i.Command == "git" && i.Arguments.Count == 2 && i.Arguments[0] == "add" && i.Arguments[1] == ".");
        _proc.Invocations.ShouldContain(i => i.Command == "git" && i.Arguments.Contains("commit"));
    }

    [Fact]
    public async Task Init_with_no_git_skips_git_commands()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        _proc.Invocations.ShouldNotContain(i => i.Command == "git");
    }

    [Fact]
    public async Task Init_git_add_failure_warns_and_does_not_claim_success()
    {
        // git add/commit exit codes used to be ignored entirely — the summary claimed
        // "Git: Initialized" even when nothing was actually staged or committed.
        _proc.ExitCodeOverrides["git add ."] = 1;
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: false);

        _console.ErrorLines.ShouldContain(l => l.Contains("git add"));
        _console.Lines.ShouldContain(l => l.Contains("Git:") && l.Contains("nothing staged"));
        // The initial commit must not even be attempted once staging failed.
        _proc.Invocations.ShouldNotContain(i => i.Command == "git" && i.Arguments.Contains("commit"));
    }

    [Fact]
    public async Task Init_git_commit_failure_warns_and_does_not_claim_success()
    {
        _proc.ExitCodeOverrides["git commit -m Initial commit from Modulus"] = 1;
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: false);

        _console.ErrorLines.ShouldContain(l => l.Contains("commit"));
        _console.Lines.ShouldContain(l => l.Contains("Git:") && l.Contains("not committed"));
    }

    [Fact]
    public async Task Init_git_all_steps_succeed_reports_initialized()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: false);

        _console.Lines.ShouldContain(l => l.Contains("Git: Initialized") && !l.Contains("("));
    }

    [Fact]
    public async Task Init_with_invalid_name_returns_error()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("123Bad", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("123Bad"));
    }

    [Fact]
    public async Task Init_into_existing_nonempty_directory_returns_error()
    {
        _fs.SeedFile(@"C:\work\EShop\existing.txt", "content");
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("already exists"));
    }

    [Fact]
    public async Task Init_with_azureservicebus_transport_adds_connection_string()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "azureservicebus", noGit: true);

        var appSettings = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\appsettings.json");
        appSettings.ShouldContain("AzureServiceBus");
        appSettings.ShouldContain("ConnectionString");
    }

    [Fact]
    public async Task Init_Program_cs_gates_openapi_and_scalar_on_IsDevelopment()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var program = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\Program.cs");
        var devGuardIndex = program.IndexOf("if (app.Environment.IsDevelopment())", StringComparison.Ordinal);
        var mapOpenApiIndex = program.IndexOf("app.MapOpenApi()", StringComparison.Ordinal);
        var mapScalarIndex = program.IndexOf("app.MapScalarApiReference(", StringComparison.Ordinal);

        devGuardIndex.ShouldBeGreaterThan(-1);
        mapOpenApiIndex.ShouldBeGreaterThan(devGuardIndex);
        mapScalarIndex.ShouldBeGreaterThan(devGuardIndex);
        program.ShouldContain("scalar.AddDocuments(app.Services.GetServices<ModuleOpenApiDocument>().Select(document => document.Name))");
    }

    [Fact]
    public async Task Init_Program_cs_places_messaging_registration_guidance_before_Build()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "rabbitmq", noGit: true);

        var program = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\Program.cs");
        var firstTopLevelStatementIndex = program.IndexOf("var builder = WebApplication.CreateBuilder(args);", StringComparison.Ordinal);
        var messagingUsingIndex = program.IndexOf("using Modulus.Messaging;", StringComparison.Ordinal);
        var migrationUsingIndex = program.IndexOf("using Modulus.Messaging.DependencyInjection;", StringComparison.Ordinal);
        var registrationIndex = program.IndexOf("AddModulusMessaging(builder.Configuration", StringComparison.Ordinal);
        var buildIndex = program.IndexOf("var app = builder.Build();", StringComparison.Ordinal);
        var migrationIndex = program.IndexOf("app.UseModulusMessagingMigrationsAsync", StringComparison.Ordinal);

        // Usings must be in the header (C# rejects them after top-level statements).
        firstTopLevelStatementIndex.ShouldBeGreaterThan(-1);
        messagingUsingIndex.ShouldBeGreaterThan(-1);
        messagingUsingIndex.ShouldBeLessThan(firstTopLevelStatementIndex);
        migrationUsingIndex.ShouldBeGreaterThan(-1);
        migrationUsingIndex.ShouldBeLessThan(firstTopLevelStatementIndex);

        // Service registration before Build(); only the migration call after it.
        registrationIndex.ShouldBeGreaterThan(-1);
        buildIndex.ShouldBeGreaterThan(registrationIndex);
        migrationIndex.ShouldBeGreaterThan(buildIndex);
    }

    [Fact]
    public async Task Init_Program_cs_wires_authentication_and_authorization()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var program = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\Program.cs");
        program.ShouldContain("AddAuthentication");
        program.ShouldContain("AddAuthorization");
        program.ShouldContain("UseAuthentication");
        program.ShouldContain("UseAuthorization");
    }

    [Fact]
    public async Task Init_ApplicationServiceExtensions_registers_canonical_pipeline_order()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var ext = _fs.ReadAllText(@"C:\work\EShop\src\BuildingBlocks.Application\DependencyInjection\ApplicationServiceExtensions.cs");
        var orderedBehaviors = new[]
        {
            "UnhandledExceptionBehavior",
            "LoggingBehavior",
            "MetricsBehavior",
            "ValidationBehavior",
            "UnitOfWorkBehavior",
        };

        var lastIndex = -1;
        foreach (var behavior in orderedBehaviors)
        {
            var idx = ext.IndexOf(behavior, StringComparison.Ordinal);
            idx.ShouldBeGreaterThan(lastIndex, $"{behavior} should appear after the previous behavior in the registration list");
            lastIndex = idx;
        }

        // The local template-shipped UnitOfWorkBehavior is gone; the import must come from the library.
        ext.ShouldNotContain("BuildingBlocks.Application.Behaviors");
        ext.ShouldContain("Modulus.Mediator.Behaviors");
    }

    [Fact]
    public async Task Init_appsettings_uses_wildcard_AllowedHosts()
    {
        // "localhost" 400s any real (non-localhost) deployment out of the box — ASP.NET Core's
        // host filtering middleware rejects the Host header for every environment except a
        // developer's own machine. "*" matches the framework's own default and leaves host
        // filtering as something the user opts into deliberately, not a scaffold footgun.
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var appSettings = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\appsettings.json");
        appSettings.ShouldContain("\"AllowedHosts\": \"*\"");
        appSettings.ShouldNotContain("\"AllowedHosts\": \"localhost\"");
    }

    [Fact]
    public async Task Init_appsettings_does_not_ship_TrustServerCertificate()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var appSettings = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\appsettings.json");
        appSettings.ShouldNotContain("TrustServerCertificate=true");
    }

    [Fact]
    public async Task Init_does_not_emit_local_UnitOfWorkBehavior_template()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Application\IUnitOfWork.cs").ShouldBeFalse();
        _fs.FileExists(@"C:\work\EShop\src\BuildingBlocks.Application\Behaviors\UnitOfWorkBehavior.cs").ShouldBeFalse();
    }

    // ── --dry-run ─────────────────────────────────────────────────

    [Fact]
    public async Task Init_dry_run_writes_no_files()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, dryRun: true);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\EShop.slnx").ShouldBeFalse();
        _fs.AllFiles.ShouldBeEmpty();
    }

    [Fact]
    public async Task Init_dry_run_runs_no_processes()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: false, dryRun: true);

        _proc.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Init_dry_run_prints_file_paths_that_would_be_created()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, dryRun: true);

        _console.Lines.ShouldContain(l => l.Contains("EShop.slnx"));
        _console.Lines.ShouldContain(l => l.Contains("Directory.Build.props"));
        _console.Lines.ShouldContain(l => l.Contains(".gitattributes"));
        _console.Lines.ShouldContain(l => l.Replace('\\', '/').Contains("openapi/.gitkeep"));
    }

    [Fact]
    public async Task Init_dry_run_returns_zero_exit_code()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, dryRun: true);

        result.ShouldBe(0);
    }

    // ── --no-restore ──────────────────────────────────────────────

    [Fact]
    public async Task Init_no_restore_skips_dotnet_restore()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, noRestore: true);

        _proc.Invocations.ShouldNotContain(i => i.Command == "dotnet" && i.Arguments.Contains("restore"));
    }

    [Fact]
    public async Task Init_no_restore_still_writes_files()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, noRestore: true);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\EShop.slnx").ShouldBeTrue();
    }

    [Fact]
    public async Task Init_no_restore_reports_skipped_in_summary()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, noRestore: true);

        _console.Lines.ShouldContain(l => l.Contains("Restore:") && l.Contains("Skipped"));
    }

    // ── --ci github ───────────────────────────────────────────────

    [Fact]
    public async Task Init_ci_github_creates_workflow_file()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, ci: "github");

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\.github\workflows\ci.yml").ShouldBeTrue();
    }

    [Fact]
    public async Task Init_without_ci_option_creates_no_workflow_file()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        _fs.FileExists(@"C:\work\EShop\.github\workflows\ci.yml").ShouldBeFalse();
    }

    [Fact]
    public async Task Init_invalid_ci_provider_returns_error()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, ci: "gitlab");

        result.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("gitlab"));
    }

    // ── --dockerfile ──────────────────────────────────────────────

    [Fact]
    public async Task Init_dockerfile_option_creates_dockerfile_and_dockerignore()
    {
        var handler = CreateHandler();

        var result = await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, includeDockerfile: true);

        result.ShouldBe(0);
        _fs.FileExists(@"C:\work\EShop\Dockerfile").ShouldBeTrue();
        _fs.FileExists(@"C:\work\EShop\.dockerignore").ShouldBeTrue();
    }

    [Fact]
    public async Task Init_without_dockerfile_option_creates_no_docker_files()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        _fs.FileExists(@"C:\work\EShop\Dockerfile").ShouldBeFalse();
        _fs.FileExists(@"C:\work\EShop\.dockerignore").ShouldBeFalse();
    }

    [Fact]
    public async Task Init_dockerfile_references_webapi_project()
    {
        var handler = CreateHandler();

        await handler.ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true, includeDockerfile: true);

        var dockerfile = _fs.ReadAllText(@"C:\work\EShop\Dockerfile");
        dockerfile.ShouldContain("src/EShop.WebApi/EShop.WebApi.csproj");
        dockerfile.ShouldContain("EShop.WebApi.dll");
    }

    [Fact]
    public async Task Init_Program_cs_configures_json_and_guards_startup_during_document_generation()
    {
        await CreateHandler().ExecuteAsync("EShop", @"C:\work", includeAspire: false, "inmemory", noGit: true);

        var program = _fs.ReadAllText(@"C:\work\EShop\src\EShop.WebApi\Program.cs").ReplaceLineEndings("\n");
        program.ShouldNotContain("builder.Services.AddOpenApi();");
        program.ShouldContain("builder.Services.ConfigureHttpJsonOptions(");
        program.ShouldContain("json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;");
        program.ShouldContain("json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());");
        program.ShouldContain("if (ModuleOpenApiExtensions.IsGeneratingDocuments)\n    builder.Services.RemoveAll<IHostedService>();\n\nvar app = builder.Build();");
        program.ShouldContain("//       if (ModuleOpenApiExtensions.IsGeneratingDocuments)\n//           options.Transport = Transport.InMemory;");
        program.ShouldContain("//   if (!ModuleOpenApiExtensions.IsGeneratingDocuments)\n//       await app.UseModulusMessagingMigrationsAsync();");
    }

    [Theory]
    [InlineData("ok", "OK", 2)]
    [InlineData("skip", "Skipped (--no-restore)", 0)]
    [InlineData("missing", "Skipped (npm not found)", 0)]
    [InlineData("install", "Failed (npm install, exit code 2)", 1)]
    [InlineData("start", "Failed (npm install, could not start)", 1)]
    [InlineData("codegen", "Failed (npm run codegen, exit code 2)", 2)]
    public async Task FrontendRunsBetweenRestoreAndGit(string scenario, string status, int calls)
    {
        if (scenario == "missing")
            _proc.Missing.Add("npm");
        if (scenario == "start")
            _proc.FailToStart = "npm";
        if (scenario is "install" or "codegen")
            _proc.ExitCodeOverrides[scenario == "install" ? "npm install" : "npm run codegen"] = 2;

        var root = _fs.GetCurrentDirectory();
        (await CreateHandler().ExecuteAsync("Shop", root, false, "inmemory", false,
            noRestore: scenario == "skip", includeWeb: true)).ShouldBe(0);
        var commands = _proc.Invocations.Select(i => i.Command + " " + string.Join(' ', i.Arguments)).ToList();
        var expected = new List<string>();
        if (scenario != "skip")
            expected.Add("dotnet restore");
        expected.AddRange(new[] { "npm install", "npm run codegen" }.Take(calls));
        expected.Add("git init");
        commands.Take(expected.Count).ShouldBe(expected);
        foreach (var call in _proc.Invocations.Where(i => i.Command == "npm"))
            call.WorkingDirectory.ShouldBe(Path.Combine(root, "Shop", "web"));
        _console.Lines.ShouldContain("  Web: Yes");
        _console.Lines.ShouldContain("  Frontend: " + status);
        if (scenario is not ("skip" or "ok"))
            _console.ErrorLines.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WebPreviewListsAllFilesWithoutLookingForNpm(bool skip)
    {
        var root = _fs.GetCurrentDirectory();
        await CreateHandler().ExecuteAsync("Shop", root, false, "inmemory", true,
            dryRun: true, noRestore: skip, includeWeb: true);
        _proc.Lookups.ShouldBeEmpty();
        _proc.Invocations.ShouldBeEmpty();
        _fs.AllFiles.ShouldBeEmpty();
        var web = Path.Combine(root, "Shop", "web");
        foreach (var file in new Modulus.Templates.TemplateEngine().GenerateWeb("Shop"))
            _console.Lines.ShouldContain(line => line.StartsWith("  create  ") &&
                line.Replace('\\', '/').EndsWith(file.RelativePath));
        if (skip)
            _console.Lines.ShouldContain("  skip    npm install / npm run codegen  (--no-restore)");
        else
        {
            _console.Lines.ShouldContain($"  run     npm install  (in {web})");
            _console.Lines.ShouldContain($"  run     npm run codegen  (in {web})");
        }
    }
}
