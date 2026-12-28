using System.Reflection;
using System.Text;

namespace Modulus.Templates;

/// <summary>
/// Reads embedded template resources, applies token replacement, and returns renderable file outputs.
/// </summary>
public sealed class TemplateEngine
{
    /// <summary>
    /// The Aspire version pinned into scaffolded AppHost csproj files (the
    /// <c>Aspire.AppHost.Sdk</c> MSBuild SDK, <c>Aspire.Hosting.AppHost</c>, and the RabbitMQ
    /// hosting integration injected for <c>--transport rabbitmq</c>), via the
    /// <c>{{AspireVersion}}</c> token. One constant so a version bump is a single edit.
    /// </summary>
    internal const string AspireVersion = "13.6.5";

    private static readonly Assembly ResourceAssembly = typeof(TemplateEngine).Assembly;

    /// <summary>
    /// Generates all files for a new solution scaffold.
    /// </summary>
    /// <summary>
    /// Root-level opt-in Docker files. Unlike <c>init/aspire/</c> (a nested folder that can be
    /// filtered by prefix), the Dockerfile and .dockerignore live at the solution root alongside
    /// unconditional files like Directory.Build.props, so they are filtered by their exact
    /// manifest path instead of a folder prefix.
    /// </summary>
    private static readonly IReadOnlySet<string> DockerFilePaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "init/Dockerfile.template",
        "init/.dockerignore.template",
    };

    public IReadOnlyList<TemplateOutput> GenerateInit(InitOptions options)
    {
        var tokens = new Dictionary<string, string>
        {
            ["{{SolutionName}}"] = options.SolutionName,
            ["{{SolutionNameLower}}"] = options.SolutionName.ToLowerInvariant(),
            ["{{RootNamespace}}"] = options.SolutionName,
            ["{{ModulusKitVersion}}"] = options.ModulusKitVersion,
            ["{{AspireVersion}}"] = AspireVersion,
        };

        var includeCi = string.Equals(options.Ci, "github", StringComparison.OrdinalIgnoreCase);

        var outputs = new List<TemplateOutput>();

        foreach (var (resourceName, templatePath) in ResourceManifest.Entries)
        {
            if (!templatePath.StartsWith("init/", StringComparison.Ordinal) || IsWebFile(templatePath))
            {
                continue;
            }

            if (!options.IncludeAspire && templatePath.StartsWith("init/aspire/", StringComparison.Ordinal))
            {
                continue;
            }

            if (!includeCi && templatePath.StartsWith("init/.github/", StringComparison.Ordinal))
            {
                continue;
            }

            if (!options.IncludeDockerfile && DockerFilePaths.Contains(templatePath))
            {
                continue;
            }

            var content = ReadResource(resourceName);
            content = ReplaceTokens(content, tokens);

            var outputPath = templatePath["init/".Length..];
            outputPath = ReplaceTokens(outputPath, tokens);
            outputPath = StripTemplateExtension(outputPath);

            outputs.Add(new TemplateOutput(outputPath, content));
        }

        if (options.IncludeAspire)
        {
            InjectAspireIntoSlnx(outputs, options.SolutionName);
            InjectAspireIntoProgram(outputs, options.SolutionName);
            InjectAspireIntoWebApiCsproj(outputs, options.SolutionName);

            if (string.Equals(options.Transport, "rabbitmq", StringComparison.OrdinalIgnoreCase))
            {
                InjectRabbitMqIntoAppHost(outputs, options.SolutionName);
            }
        }

        if (options.IncludeWeb)
        {
            var name = options.SolutionName;
            outputs.AddRange(GenerateWeb(name));
            Apply($"src/{name}.WebApi/Program.cs", WebWiring.HostProgram);
            if (options.IncludeAspire)
            {
                Apply($"aspire/{name}.AppHost/Program.cs", text => WebWiring.AppHostProgram(text, name));
                Apply($"aspire/{name}.AppHost/{name}.AppHost.csproj", WebWiring.AppHostProject);
                Apply("Directory.Packages.props", WebWiring.PackageVersions);
            }

            if (includeCi)
                Apply(".github/workflows/ci.yml", WebWiring.CiWorkflow);
            if (options.IncludeDockerfile)
                Apply("Dockerfile", WebWiring.Dockerfile);
        }

        return outputs;

        void Apply(string path, Func<string, WebEdit> edit)
        {
            var index = outputs.FindIndex(file => file.RelativePath == path);
            if (index < 0)
                throw new InvalidOperationException($"Missing template for {path}.");

            var result = edit(outputs[index].Content);
            if (result.Status != WebEditStatus.Applied)
                throw new InvalidOperationException($"{path}: {result.Reason ?? result.Status.ToString()}");

            outputs[index] = new TemplateOutput(path, result.Text!);
        }
    }

    private static bool IsWebFile(string path) =>
        path.StartsWith("init/web/", StringComparison.Ordinal) ||
        path == "init/src/{{SolutionName}}.WebApi/wwwroot/.gitkeep";

    public IReadOnlyList<TemplateOutput> GenerateWeb(string solutionName) =>
        RenderWeb("init/", IsWebFile, new()
        {
            ["{{SolutionName}}"] = solutionName,
            ["{{SolutionNameLower}}"] = solutionName.ToLowerInvariant(),
        });

    public IReadOnlyList<TemplateOutput> GenerateModuleWeb(ModuleOptions options) =>
        RenderWeb("module-web/", path => path.StartsWith("module-web/", StringComparison.Ordinal), new()
        {
            ["{{ModuleName}}"] = options.ModuleName,
            ["{{ModuleNameLower}}"] = options.ModuleName.ToLowerInvariant(),
            ["{{ModuleNameCamel}}"] = char.ToLowerInvariant(options.ModuleName[0]) + options.ModuleName[1..],
        });

    private static IReadOnlyList<TemplateOutput> RenderWeb(
        string prefix, Func<string, bool> include, Dictionary<string, string> tokens)
    {
        return ResourceManifest.Entries.Where(entry => include(entry.Value))
            .Select(entry => new TemplateOutput(
                StripTemplateExtension(ReplaceTokens(entry.Value[prefix.Length..], tokens)),
                ReplaceTokens(ReadResource(entry.Key), tokens)))
            .ToList();
    }

    /// <summary>
    /// Generates all files for a new module scaffold.
    /// </summary>
    public IReadOnlyList<TemplateOutput> GenerateModule(ModuleOptions options)
    {
        var tokens = new Dictionary<string, string>
        {
            ["{{SolutionName}}"] = options.SolutionName,
            ["{{SolutionNameLower}}"] = options.SolutionName.ToLowerInvariant(),
            ["{{RootNamespace}}"] = options.SolutionName,
            ["{{ModuleName}}"] = options.ModuleName,
            ["{{ModuleNameLower}}"] = options.ModuleName.ToLowerInvariant(),
        };

        var outputs = new List<TemplateOutput>();

        foreach (var (resourceName, templatePath) in ResourceManifest.Entries)
        {
            if (!templatePath.StartsWith("module/", StringComparison.Ordinal))
            {
                continue;
            }

            var content = ReadResource(resourceName);
            content = ReplaceTokens(content, tokens);

            var outputPath = templatePath["module/".Length..];
            outputPath = ReplaceTokens(outputPath, tokens);
            outputPath = StripTemplateExtension(outputPath);

            outputs.Add(new TemplateOutput(outputPath, content));
        }

        return outputs;
    }

    private static string ReadResource(string resourceName)
    {
        using var stream = ResourceAssembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource not found: {resourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string ReplaceTokens(string input, Dictionary<string, string> tokens)
    {
        foreach (var (token, value) in tokens)
        {
            input = input.Replace(token, value);
        }

        return input;
    }

    private static string StripTemplateExtension(string path)
    {
        if (path.EndsWith(".template", StringComparison.Ordinal))
        {
            return path[..^".template".Length];
        }

        return path;
    }

    private static void InjectAspireIntoProgram(List<TemplateOutput> outputs, string solutionName)
    {
        var programIndex = outputs.FindIndex(o =>
            o.RelativePath.EndsWith("Program.cs", StringComparison.Ordinal)
            && o.RelativePath.Contains($"{solutionName}.WebApi"));

        if (programIndex < 0)
        {
            return;
        }

        var program = outputs[programIndex];
        var content = program.Content;

        content = content.Replace(
            "var builder = WebApplication.CreateBuilder(args);",
            "var builder = WebApplication.CreateBuilder(args);\n\nbuilder.AddServiceDefaults();");

        // NOTE: the host template actually emits `app.MapAllModuleEndpoints();` (see
        // Program.cs.template) — a prior version of this anchor read `app.MapModuleEndpoints();`,
        // which never matches, so `--aspire` never injected `MapDefaultEndpoints()`.
        content = content.Replace(
            "app.MapAllModuleEndpoints();",
            "app.MapDefaultEndpoints();\n\napp.MapAllModuleEndpoints();");

        outputs[programIndex] = program with { Content = content };
    }

    private static void InjectAspireIntoWebApiCsproj(List<TemplateOutput> outputs, string solutionName)
    {
        var csprojIndex = outputs.FindIndex(o =>
            o.RelativePath.EndsWith($"{solutionName}.WebApi.csproj", StringComparison.Ordinal));

        if (csprojIndex < 0)
        {
            return;
        }

        var csproj = outputs[csprojIndex];
        var serviceDefaultsRef =
            $"  <ItemGroup>\n" +
            $"    <ProjectReference Include=\"..\\..\\aspire\\{solutionName}.ServiceDefaults\\{solutionName}.ServiceDefaults.csproj\" />\n" +
            $"  </ItemGroup>\n\n";

        var content = csproj.Content.Replace("</Project>", serviceDefaultsRef + "</Project>");
        outputs[csprojIndex] = csproj with { Content = content };
    }

    private static void InjectRabbitMqIntoAppHost(List<TemplateOutput> outputs, string solutionName)
    {
        // AppHost Program.cs: add the RabbitMQ container resource and reference it from the WebApi.
        var programIndex = outputs.FindIndex(o =>
            o.RelativePath.EndsWith("Program.cs", StringComparison.Ordinal)
            && o.RelativePath.Contains($"{solutionName}.AppHost"));

        if (programIndex >= 0)
        {
            var program = outputs[programIndex];
            var content = program.Content.Replace(
                $"builder.AddProject<Projects.{solutionName}_WebApi>(\"webapi\");",
                $"var rabbitmq = builder.AddRabbitMQ(\"messaging\");\n\n" +
                $"builder.AddProject<Projects.{solutionName}_WebApi>(\"webapi\")\n" +
                $"    .WithReference(rabbitmq)\n" +
                $"    .WaitFor(rabbitmq);");

            outputs[programIndex] = program with { Content = content };
        }

        // AppHost csproj: add the RabbitMQ hosting integration package.
        var csprojIndex = outputs.FindIndex(o =>
            o.RelativePath.EndsWith($"{solutionName}.AppHost.csproj", StringComparison.Ordinal));

        if (csprojIndex >= 0)
        {
            var csproj = outputs[csprojIndex];
            // Versionless under the scaffold's Central Package Management; the pin lives in
            // Directory.Packages.props ({{AspireVersion}}).
            var content = csproj.Content.Replace(
                "<PackageReference Include=\"Aspire.Hosting.AppHost\" />",
                "<PackageReference Include=\"Aspire.Hosting.AppHost\" />\n" +
                "    <PackageReference Include=\"Aspire.Hosting.RabbitMQ\" />");

            outputs[csprojIndex] = csproj with { Content = content };
        }
    }

    private static void InjectAspireIntoSlnx(List<TemplateOutput> outputs, string solutionName)
    {
        var slnxIndex = outputs.FindIndex(o => o.RelativePath.EndsWith(".slnx", StringComparison.Ordinal));
        if (slnxIndex < 0)
        {
            return;
        }

        var slnx = outputs[slnxIndex];
        var aspireEntries = $"""
          <Folder Name="/aspire/">
            <Project Path="aspire/{solutionName}.AppHost/{solutionName}.AppHost.csproj" />
            <Project Path="aspire/{solutionName}.ServiceDefaults/{solutionName}.ServiceDefaults.csproj" />
          </Folder>
        """;

        var content = slnx.Content.Replace("</Solution>", aspireEntries + "\n</Solution>");
        outputs[slnxIndex] = slnx with { Content = content };
    }
}
