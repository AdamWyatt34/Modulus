using System.Reflection;
using System.Text;
using System.Text.Json;
using Modulus.Cli.Infrastructure;
using Modulus.Cli.Validation;
using Modulus.Templates;

namespace Modulus.Cli.Handlers;

public sealed class InitHandler(
    IFileSystem fileSystem,
    IProcessRunner processRunner,
    IConsoleOutput console)
{
    private static readonly HashSet<string> ValidCiProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "github",
    };

    public async Task<int> ExecuteAsync(
        string solutionName,
        string outputDirectory,
        bool includeAspire,
        string transport,
        bool noGit,
        string? modulusKitVersion = null,
        bool dryRun = false,
        bool noRestore = false,
        string? ci = null,
        bool includeDockerfile = false,
        bool includeWeb = false)
    {
        if (!CSharpIdentifierValidator.IsValid(solutionName))
        {
            console.WriteError($"'{solutionName}' is not a valid C# identifier. Use PascalCase with letters, digits, and underscores.");
            return 1;
        }

        if (ci is not null && !ValidCiProviders.Contains(ci))
        {
            console.WriteError($"Invalid --ci provider '{ci}'. Valid values: github.");
            return 1;
        }

        var solutionRoot = Path.Combine(outputDirectory, solutionName);

        if (fileSystem.DirectoryExists(solutionRoot))
        {
            var existing = fileSystem.GetFiles(solutionRoot, "*", SearchOption.TopDirectoryOnly);
            var existingDirs = fileSystem.GetDirectories(solutionRoot);
            if (existing.Count > 0 || existingDirs.Count > 0)
            {
                console.WriteError($"Directory '{solutionRoot}' already exists and is not empty.");
                return 1;
            }
        }

        var engine = new TemplateEngine();
        var initOptions = new InitOptions
        {
            SolutionName = solutionName,
            IncludeAspire = includeAspire,
            Transport = transport,
            Ci = ci,
            IncludeDockerfile = includeDockerfile,
            IncludeWeb = includeWeb,
        };

        // Default from the CLI's own MinVer-stamped version, not InitOptions' fallback:
        // the Templates assembly is unversioned, so its informational version is always 1.0.0.
        modulusKitVersion = string.IsNullOrWhiteSpace(modulusKitVersion)
            ? ResolveCliVersion()
            : modulusKitVersion;

        if (!string.IsNullOrWhiteSpace(modulusKitVersion))
        {
            initOptions = initOptions with { ModulusKitVersion = modulusKitVersion };
        }

        var outputs = engine.GenerateInit(initOptions);

        var webDirectory = Path.Combine(solutionRoot, "web");
        if (dryRun)
        {
            console.WriteLine($"Dry run — no files were written and no processes were run. Solution '{solutionName}' would be created at {solutionRoot}:");

            foreach (var output in outputs)
            {
                var previewPath = PathGuard.EnsureContained(solutionRoot, output.RelativePath);
                console.WriteLine($"  create  {previewPath}");
            }

            console.WriteLine(!noRestore
                ? $"  run     dotnet restore  (in {solutionRoot})"
                : "  skip    dotnet restore  (--no-restore)");

            if (includeWeb)
            {
                if (noRestore)
                    console.WriteLine("  skip    npm install / npm run codegen  (--no-restore)");
                else
                    PreviewFrontend(console, webDirectory);
            }

            if (!noGit)
            {
                console.WriteLine($"  run     git init  (in {solutionRoot})");
                console.WriteLine($"  run     git add .  (in {solutionRoot})");
                console.WriteLine("  run     git commit -m \"Initial commit from Modulus\"");
            }
            else
            {
                console.WriteLine("  skip    git init / git add / git commit  (--no-git)");
            }

            console.WriteLine("Re-run without --dry-run to apply.");
            return 0;
        }

        var fileCount = 0;
        foreach (var output in outputs)
        {
            var content = output.Content;

            if (output.RelativePath.EndsWith("appsettings.json", StringComparison.OrdinalIgnoreCase))
            {
                content = InjectMessagingConfig(content, transport);
            }

            var fullPath = PathGuard.EnsureContained(solutionRoot, output.RelativePath);
            var dir = fileSystem.GetDirectoryName(fullPath)
                ?? throw new InvalidOperationException($"Could not determine directory for path: {fullPath}");
            fileSystem.CreateDirectory(dir);
            fileSystem.WriteAllText(fullPath, content);
            fileCount++;
        }

        console.WriteLine($"Created solution '{solutionName}' with {fileCount} files.");

        var restoreStatus = "Skipped (--no-restore)";
        if (!noRestore)
        {
            var restoreResult = await processRunner.RunAsync("dotnet", ["restore"], solutionRoot);
            if (restoreResult != 0)
            {
                console.WriteError($"Warning: dotnet restore failed with exit code {restoreResult}. You may need to run it manually.");
                restoreStatus = $"Failed (exit code {restoreResult})";
            }
            else
            {
                restoreStatus = "OK";
            }
        }

        var frontend = includeWeb
            ? await InstallFrontendAsync(processRunner, console, webDirectory, noRestore)
            : null;
        var gitStatus = "Skipped";

        if (!noGit)
        {
            var gitResult = await processRunner.RunAsync("git", ["init"], solutionRoot);
            if (gitResult != 0)
            {
                console.WriteError($"Warning: git init failed with exit code {gitResult}. You may need to initialize the repository manually.");
                gitStatus = "Failed (init)";
            }
            else
            {
                var addResult = await processRunner.RunAsync("git", ["add", "."], solutionRoot);
                if (addResult != 0)
                {
                    console.WriteError($"Warning: 'git add .' failed with exit code {addResult}. The repository was initialized, but nothing was staged — commit manually once resolved.");
                    gitStatus = "Initialized (nothing staged)";
                }
                else
                {
                    var commitResult = await processRunner.RunAsync("git", ["commit", "-m", "Initial commit from Modulus"], solutionRoot);
                    if (commitResult != 0)
                    {
                        console.WriteError($"Warning: the initial commit failed with exit code {commitResult}. Files are staged but not committed.");
                        gitStatus = "Initialized (not committed)";
                    }
                    else
                    {
                        gitStatus = "Initialized";
                    }
                }
            }
        }

        console.WriteSuccess($"Solution '{solutionName}' created successfully at {solutionRoot}");
        console.WriteLine($"  Aspire: {(includeAspire ? "Yes" : "No")}");
        console.WriteLine($"  Transport: {transport}");
        console.WriteLine($"  CI: {(ci is null ? "None" : ci)}");
        console.WriteLine($"  Dockerfile: {(includeDockerfile ? "Yes" : "No")}");
        console.WriteLine($"  Restore: {restoreStatus}");
        if (includeWeb)
        {
            console.WriteLine("  Web: Yes");
            console.WriteLine($"  Frontend: {frontend}");
        }
        console.WriteLine($"  Git: {gitStatus}");

        return 0;
    }

    internal static void PreviewFrontend(IConsoleOutput console, string webDirectory)
    {
        console.WriteLine($"  run     npm install  (in {webDirectory})");
        console.WriteLine($"  run     npm run codegen  (in {webDirectory})");
    }

    internal static async Task<string> InstallFrontendAsync(
        IProcessRunner processRunner, IConsoleOutput console, string webDirectory, bool noRestore)
    {
        if (noRestore)
            return "Skipped (--no-restore)";

        var npm = processRunner.FindOnPath("npm");
        if (npm is null)
        {
            console.WriteError("Warning: npm not found. Run 'npm install' and 'npm run codegen' in web/.");
            return "Skipped (npm not found)";
        }

        foreach (var arguments in new string[][] { ["install"], ["run", "codegen"] })
        {
            var command = "npm " + string.Join(' ', arguments);
            console.WriteLine($"Running {command} in {webDirectory}...");
            int exit;
            try
            {
                exit = await processRunner.RunAsync(npm, arguments, webDirectory);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                console.WriteError($"Warning: could not start {command}: {ex.Message}");
                return $"Failed ({command}, could not start)";
            }

            if (exit != 0)
            {
                console.WriteError($"Warning: {command} failed with exit code {exit}. Run it manually in web/.");
                return $"Failed ({command}, exit code {exit})";
            }
        }

        return "OK";
    }

    internal static string? ResolveCliVersion()
    {
        var version = typeof(InitHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (version is null)
            return null;

        // Strip the +commitHash suffix if present (e.g. "1.2.0+abc123" → "1.2.0")
        var plusIndex = version.IndexOf('+');
        return plusIndex >= 0 ? version[..plusIndex] : version;
    }

    internal static string InjectMessagingConfig(string appSettingsContent, string transport)
    {
        using var doc = JsonDocument.Parse(appSettingsContent);
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        writer.WriteStartObject();

        foreach (var property in doc.RootElement.EnumerateObject())
        {
            property.WriteTo(writer);
        }

        writer.WritePropertyName("Messaging");
        writer.WriteStartObject();
        writer.WriteString("Transport", transport switch
        {
            "rabbitmq" => "RabbitMq",
            "azureservicebus" => "AzureServiceBus",
            _ => "InMemory",
        });

        if (transport is "rabbitmq" or "azureservicebus")
        {
            writer.WriteString("ConnectionString", "");
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
