using Shouldly;
using Xunit;

namespace Modulus.Templates.Tests;

public class WebWiringTests
{
    private const string Host = "var app = builder.Build();\napp.UseAuthentication();\napp.MapAllModuleEndpoints();";
    private const string Project = "builder.AddProject<Projects.Shop_WebApi>(\"webapi\");";
    private const string Run = "builder.Build().Run();";
    private const string Docker = "FROM sdk:12 AS build\nCOPY --from=build /app/publish .";
    private const string Test = "  - name: Test";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void GeneratedFilesKeepEndingsAndAreIdempotent(string ending)
    {
        var options = new InitOptions { SolutionName = "UseSpace", IncludeAspire = true, IncludeDockerfile = true, Ci = "github" };
        var files = new TemplateEngine().GenerateInit(options).ToDictionary(f => f.RelativePath, f => f.Content);
        Check("src/UseSpace.WebApi/Program.cs", WebWiring.HostProgram, WebWiring.StaticFiles, WebWiring.Fallbacks);
        Check("aspire/UseSpace.AppHost/Program.cs", s => WebWiring.AppHostProgram(s, "UseSpace"),
            WebWiring.ProjectPrefix + WebWiring.ProjectCall("UseSpace"), WebWiring.Vite);
        Check("aspire/UseSpace.AppHost/UseSpace.AppHost.csproj", WebWiring.AppHostProject, WebWiring.JavaScriptReference);
        Check("Directory.Packages.props", WebWiring.PackageVersions, WebWiring.JavaScriptVersion("13.6.5"));
        Check(".github/workflows/ci.yml", WebWiring.CiWorkflow, WebWiring.ContractCheck, WebWiring.NodeSteps);
        Check("Dockerfile", WebWiring.Dockerfile, WebWiring.NodeStage, WebWiring.CopyDist);

        void Check(string path, Func<string, WebEdit> edit, params string[] blocks)
        {
            var result = edit(files[path].ReplaceLineEndings(ending));
            result.Status.ShouldBe(WebEditStatus.Applied, result.Reason);
            var output = result.Text!;
            output.ShouldBe(edit(files[path].ReplaceLineEndings("\n")).Text!.ReplaceLineEndings(ending));
            edit(output).Status.ShouldBe(WebEditStatus.AlreadyWired);
            foreach (var block in blocks)
                foreach (var line in block.ReplaceLineEndings("\n").Split('\n'))
                    output.ShouldContain(line);
        }
    }

    [Fact]
    public void AppliesAllEditsToReleasedSolution()
    {
        // Keep this CLI 4.1.0 output independent of template changes because add-web supports solutions from 4.1.0 on.
        const string host = """
            using System.Text.Json.Serialization;
            using Microsoft.Extensions.DependencyInjection.Extensions;
            using Old.BuildingBlocks.Infrastructure.OpenApi;
            using Old.BuildingBlocks.Application.DependencyInjection;
            using Old.WebApi;
            using Old.WebApi.Middleware;
            using Microsoft.AspNetCore.Diagnostics.HealthChecks;
            using Scalar.AspNetCore;

            var builder = WebApplication.CreateBuilder(args);

            builder.AddServiceDefaults();

            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
                json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

            builder.Services.AddProblemDetails();
            builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
            builder.Services.AddHealthChecks();

            builder.Services.AddAuthentication();
            builder.Services.AddAuthorization();

            builder.Services.AddApplicationServices();
            builder.Services.AddModulusHandlers();
            builder.Services.AddAllModules(builder.Configuration);



            if (ModuleOpenApiExtensions.IsGeneratingDocuments)
                builder.Services.RemoveAll<IHostedService>();

            var app = builder.Build();


            app.UseExceptionHandler();
            app.UseStatusCodePages();

            if (!app.Environment.IsDevelopment())
            {
                app.UseHsts();
                app.UseHttpsRedirection();
            }

            app.UseAuthentication();
            app.UseAuthorization();

            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi();
                app.MapScalarApiReference(scalar =>
                    scalar.AddDocuments(app.Services.GetServices<ModuleOpenApiDocument>().Select(document => document.Name)));
            }

            app.MapHealthChecks("/healthz");
            app.MapHealthChecks("/readyz", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready"),
            });

            app.MapDefaultEndpoints();

            app.MapAllModuleEndpoints();

            app.Run();

            public partial class Program;

            """;

        const string app = """
            var builder = DistributedApplication.CreateBuilder(args);

            var rabbitmq = builder.AddRabbitMQ("messaging");

            builder.AddProject<Projects.Old_WebApi>("webapi")
                .WithReference(rabbitmq)
                .WaitFor(rabbitmq);

            builder.Build().Run();

            """;

        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">

              <Sdk Name="Aspire.AppHost.Sdk" Version="13.6.5" />

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <IsAspireHost>true</IsAspireHost>
                <NoWarn>$(NoWarn);ASPIRE010</NoWarn>
              </PropertyGroup>

              <ItemGroup>
                <ProjectReference Include="..\..\src\Old.WebApi\Old.WebApi.csproj" />
              </ItemGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Hosting.AppHost" />
                <PackageReference Include="Aspire.Hosting.RabbitMQ" />
                <PackageReference Include="YamlDotNet" />
              </ItemGroup>

            </Project>

            """;

        const string props = """
            <Project>

              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>

              <ItemGroup>





                <PackageVersion Include="Aspire.Hosting.AppHost" Version="13.6.5" />

              </ItemGroup>

            </Project>

            """;

        const string workflow = """
            name: CI

            on:
              push:
                branches: [main]
              pull_request:
                branches: [main]

            permissions:
              contents: read

            jobs:
              build:
                runs-on: ubuntu-latest

                steps:
                  - name: Checkout
                    uses: actions/checkout@v4

                  - name: Setup .NET
                    uses: actions/setup-dotnet@v4
                    with:
                      dotnet-version: '10.0.x'

                  - name: Restore
                    run: dotnet restore Old.slnx

                  - name: Build
                    run: dotnet build Old.slnx --configuration Release --no-restore

                  - name: Test
                    run: dotnet test Old.slnx --configuration Release --no-build

            """;

        const string dockerfile = """
            FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
            WORKDIR /src

            COPY . .
            RUN dotnet restore "Old.slnx"
            RUN dotnet publish "src/Old.WebApi/Old.WebApi.csproj" \
                --configuration Release \
                --no-restore \
                --output /app/publish

            FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
            WORKDIR /app
            COPY --from=build /app/publish .
            ENTRYPOINT ["dotnet", "Old.WebApi.dll"]

            """;

        WebWiring.HostProgram(host).Status.ShouldBe(WebEditStatus.Applied);
        WebWiring.AppHostProgram(app, "Old").Status.ShouldBe(WebEditStatus.Applied);
        WebWiring.AppHostProject(project).Status.ShouldBe(WebEditStatus.Applied);
        WebWiring.PackageVersions(props).Status.ShouldBe(WebEditStatus.Applied);
        WebWiring.CiWorkflow(workflow).Status.ShouldBe(WebEditStatus.Applied);
        WebWiring.Dockerfile(dockerfile).Status.ShouldBe(WebEditStatus.Applied);
    }

    [Fact]
    public void DockerfileSeparatesCopyFromUnterminatedPublishLine()
    {
        var result = WebWiring.Dockerfile(Docker);
        result.Status.ShouldBe(WebEditStatus.Applied);
        result.Text.ShouldEndWith("COPY --from=build /app/publish .\n" + WebWiring.CopyDist + "\n");
    }

    [Theory]
    [InlineData("app.UseHttpsRedirection(); // TLS")]
    [InlineData("if (enabled) { } // TLS")]
    [InlineData("#region X")]
    [InlineData("#endregion")]
    [InlineData("// app.UseStaticFiles();")]
    public void HostAcceptsFinishedStatementsAndComments(string previous)
    {
        var input = Host.Replace("app.UseAuthentication();", previous + "\napp.UseAuthentication();");
        WebWiring.HostProgram(input).Status.ShouldBe(WebEditStatus.Applied);
    }

    [Theory]
    [InlineData("#endif\napp.UseAuthentication();")]
    [InlineData("#endif // end;\napp.UseAuthentication();")]
    [InlineData("if (enabled)\napp.UseAuthentication();")]
    [InlineData("if (enabled)\n{\n    app.UseAuthentication();\n}")]
    [InlineData("/*\napp.UseAuthentication();\n*/")]
    [InlineData("#if DEBUG\napp.UseAuthentication();")]
    [InlineData("// app.UseAuthentication();")]
    [InlineData("app.UseAuthentication();\napp.UseAuthentication();")]
    [InlineData("app.UseStaticFiles();\napp.UseAuthentication();")]
    [InlineData("app.MapFallbackToFile(\"a\");\napp.UseAuthentication();")]
    [InlineData("app.UseSpa(x);\napp.UseAuthentication();")]
    [InlineData("\uFFFD\napp.UseAuthentication();")]
    public void UnsafeHost(string replacement) =>
        Unchanged(WebWiring.HostProgram(Host.Replace("app.UseAuthentication();", replacement)));

    [Theory]
    [InlineData("if (builder.ExecutionContext.IsRunMode)\n")]
    [InlineData("var api =\n")]
    [InlineData("builder.AddContainer(\"web\", \"nginx\");\n")]
    [InlineData("builder.AddViteApp();\n")]
    [InlineData("var webapi = api;\n")]
    [InlineData(Project + "\n")]
    [InlineData(Run + "\n")]
    [InlineData("//")]
    public void UnsafeAppHost(string prefix) =>
        Unchanged(WebWiring.AppHostProgram(prefix + Project + "\n" + Run, "Shop"));

    [Theory]
    [InlineData("<Project>")]
    [InlineData("<Project />")]
    [InlineData("<Project>\n<PackageVersion Include=\"Aspire.Hosting.AppHost\" Version=\"$(Version)\" />\n</Project>")]
    public void UnsafeXml(string text)
    {
        Unchanged(WebWiring.PackageVersions(text));
        Unchanged(WebWiring.AppHostProject(text));
    }

    [Theory]
    [InlineData("  timeout-minutes: 1")]
    [InlineData("other:")]
    [InlineData("\trun: command")]
    [InlineData("    run: npm ci")]
    [InlineData("    uses: actions/setup-node")]
    [InlineData("    run: git diff --exit-code")]
    [InlineData(Test)]
    public void UnsafeWorkflow(string suffix) => Unchanged(WebWiring.CiWorkflow(Test + "\n" + suffix));

    [Fact]
    public void WorkflowKeepsIndentAndTerminatesLastLine()
    {
        var output = WebWiring.CiWorkflow(Test + "\r\n    run: test").Text!;
        output.ShouldStartWith("  - name: Check");
        output.ShouldContain("run: test\r\n\r\n  - name: Setup Node");
        output.ShouldEndWith("    run: npm run verify\r\n");
    }

    [Theory]
    [InlineData("FROM node AS web")]
    [InlineData("COPY --from=web a b")]
    [InlineData("COPY assets wwwroot")]
    [InlineData("FROM sdk AS build")]
    [InlineData("COPY --from=build /app/publish .")]
    public void UnsafeDockerfile(string suffix) => Unchanged(WebWiring.Dockerfile(Docker + "\n" + suffix));

    private static void Unchanged(WebEdit result)
    {
        result.Status.ShouldBe(WebEditStatus.LeftAlone);
        result.Text.ShouldBeNull();
        result.Reason.ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("UseFileServer")]
    [InlineData("UseDefaultFiles")]
    [InlineData("MapStaticAssets")]
    [InlineData("MapFallback")]
    [InlineData("UseSpaStaticFiles")]
    public void ExistingMiddlewarePreventsPartialHostChanges(string method) =>
        Unchanged(WebWiring.HostProgram(Host + $"\napp.{method} ();"));

    [Fact]
    public void MissingAndCommentedAnchorsDoNotCount()
    {
        Unchanged(WebWiring.HostProgram(Host.Replace("app.MapAll", "// app.MapAll")));
        Unchanged(WebWiring.HostProgram(Host.Replace("var app", "// var app")));
        Unchanged(WebWiring.AppHostProgram(Project + "\n// " + Run, "Shop"));
        Unchanged(WebWiring.AppHostProgram(Project + "\nif (enabled)\n" + Run, "Shop"));
        Unchanged(WebWiring.AppHostProgram("    " + Project + "\n" + Run, "Shop"));
        Unchanged(WebWiring.CiWorkflow("# - name: Test"));
        Unchanged(WebWiring.Dockerfile("# " + Docker));
        Unchanged(WebWiring.Dockerfile(Docker.Replace("COPY", "# COPY")));
        Unchanged(WebWiring.AppHostProject("<Project>\n<!--\n<PackageReference Include=\"Aspire.Hosting.AppHost\" />\n-->\n</Project>"));
    }

    [Fact]
    public void EachHostInsertionUsesItsOwnAnchorEnding()
    {
        var input = Host.Replace("();\napp.Map", "();\r\napp.Map") + "\n";
        var result = WebWiring.HostProgram(input);
        result.Text.ShouldBe(input.Replace("app.UseAuthentication();", "app.UseStaticFiles();\r\n\r\napp.UseAuthentication();")
            + "\n" + WebWiring.Fallbacks.ReplaceLineEndings("\n") + "\n");
    }

    [Fact]
    public void InvalidInputIsNeverRewritten()
    {
        const string invalid = "\uFFFD";
        WebEdit[] results =
        [
            WebWiring.HostProgram(Host + invalid),
            WebWiring.AppHostProgram(Project + "\n" + Run + invalid, "Shop"),
            WebWiring.PackageVersions(invalid),
            WebWiring.AppHostProject(invalid),
            WebWiring.CiWorkflow(Test + invalid),
            WebWiring.Dockerfile(Docker + invalid),
        ];
        foreach (var result in results)
        {
            Unchanged(result);
            result.Reason.ShouldBe("it is not valid UTF-8");
        }
    }
}
