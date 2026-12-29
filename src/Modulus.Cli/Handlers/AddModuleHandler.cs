using System.Xml;
using System.Xml.Linq;
using Modulus.Cli.Infrastructure;
using Modulus.Cli.Validation;
using Modulus.Templates;

namespace Modulus.Cli.Handlers;

public sealed class AddModuleHandler(
    IFileSystem fileSystem,
    IProcessRunner processRunner,
    IConsoleOutput console,
    SolutionFinder solutionFinder)
{
    public async Task<int> ExecuteAsync(
        string moduleName,
        string? solutionPath,
        bool noEndpoints,
        bool dryRun = false,
        bool noRestore = false)
    {
        if (!CSharpIdentifierValidator.IsValid(moduleName))
        {
            console.WriteError($"'{moduleName}' is not a valid C# identifier. Use PascalCase with letters, digits, and underscores.");
            return 1;
        }

        var slnxPath = solutionFinder.ResolveSolutionPath(solutionPath, fileSystem.GetCurrentDirectory());
        if (slnxPath is null)
        {
            console.WriteError(solutionFinder.DescribeResolutionFailure(solutionPath));
            return 1;
        }

        var solutionRoot = fileSystem.GetDirectoryName(fileSystem.GetFullPath(slnxPath))
            ?? throw new InvalidOperationException($"Could not determine directory for path: {slnxPath}");
        var solutionName = SolutionFinder.GetSolutionName(slnxPath);

        if (!solutionFinder.IsModulusSolution(solutionRoot, solutionName))
        {
            console.WriteError($"The solution at '{solutionRoot}' does not appear to be a Modulus solution (Program.cs not found in {solutionName}.WebApi).");
            return 1;
        }

        var moduleDir = Path.Combine(solutionRoot, "src", "Modules", moduleName);
        if (fileSystem.DirectoryExists(moduleDir))
        {
            console.WriteError($"Module '{moduleName}' already exists at '{moduleDir}'.");
            return 1;
        }

        var lower = moduleName.ToLowerInvariant();
        var web = fileSystem.FileExists(Path.Combine(solutionRoot, "web", "kubb.config.ts"));
        if (web)
        {
            foreach (var folder in new[] { "modules", "routes" })
            {
                var path = PathGuard.EnsureContained(solutionRoot, $"web/src/{folder}/{lower}");
                if (fileSystem.DirectoryExists(path))
                {
                    console.WriteError($"Frontend directory '{path}' already exists. Move or rename it before adding '{moduleName}'.");
                    return 1;
                }
            }
        }

        var hasDocuments = fileSystem.FileExists(Path.Combine(solutionRoot, "src", "BuildingBlocks.Infrastructure",
            "OpenApi", "ModuleOpenApiExtensions.cs"));
        var engine = new TemplateEngine();
        var options = new ModuleOptions { ModuleName = moduleName, SolutionName = solutionName };
        var outputs = engine.GenerateModule(options);

        var filtered = new List<TemplateOutput>(outputs);

        if (noEndpoints)
        {
            filtered.RemoveAll(o => o.RelativePath.Contains($".Api{Path.DirectorySeparatorChar}")
                || o.RelativePath.Contains(".Api/"));

            // H-CLI4: without an Api project the module maps zero HTTP endpoints, so the
            // scaffolded integration test that GETs one would be red out of the box (or, at
            // best, meaningless) — exclude it the same way the Api project's own files are
            // excluded above. This file doesn't live under a ".Api/" path, so the removal above
            // never catches it.
            filtered.RemoveAll(o => o.RelativePath.EndsWith($"{moduleName}EndpointTests.cs", StringComparison.OrdinalIgnoreCase));

            for (var i = 0; i < filtered.Count; i++)
            {
                var output = filtered[i];

                if (output.RelativePath.EndsWith("LayerDependencyTests.cs", StringComparison.OrdinalIgnoreCase))
                {
                    filtered[i] = output with { Content = StripApiReferencesFromArchTests(output.Content) };
                }

                if (output.RelativePath.EndsWith("Module.cs", StringComparison.OrdinalIgnoreCase)
                    && output.Content.Contains(".Api.Endpoints"))
                {
                    filtered[i] = output with { Content = StripApiReferencesFromModuleClass(output.Content) };
                }

                if (output.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                    && output.Content.Contains($"{moduleName}.Api"))
                {
                    filtered[i] = filtered[i] with { Content = RemoveApiProjectReference(filtered[i].Content, moduleName) };
                }
            }
        }
        else if (!hasDocuments)
        {
            // Hosts without per-module documents publish only the default document, which omits endpoints that name a group.
            var group = $".WithGroupName(\"{moduleName.ToLowerInvariant()}\")";
            for (var i = 0; i < filtered.Count; i++)
            {
                var output = filtered[i];
                if (output.RelativePath.EndsWith("Module.cs", StringComparison.OrdinalIgnoreCase))
                    filtered[i] = output with { Content = StripModuleOpenApi(output.Content) };
                else if (output.RelativePath.EndsWith("EndpointRegistration.cs", StringComparison.OrdinalIgnoreCase))
                    filtered[i] = output with { Content = output.Content.Replace(group, "") };
            }

            console.WriteLine($"Note: src/BuildingBlocks.Infrastructure/OpenApi/ModuleOpenApiExtensions.cs was not found, so '{moduleName}' is generated for a host with a single OpenAPI document." +
                (web ? " No frontend files were created because the module has no contract of its own." : ""));
        }

        const string upgradeGuide = "https://adamwyatt34.github.io/Modulus/messaging/outbox-pattern#solutions-scaffolded-before-5-0-0";
        var baseContext = Path.Combine(solutionRoot, "src", "BuildingBlocks.Infrastructure", "Persistence", "BaseDbContext.cs");
        if (PredatesModuleMessaging(Path.Combine(solutionRoot, "Directory.Packages.props")))
        {
            var index = filtered.FindIndex(o => o.RelativePath.EndsWith($"{moduleName}Module.cs", StringComparison.Ordinal));
            var module = filtered[index];
            var lines = module.Content.Split('\n').ToList();
            var start = lines.FindIndex(line => line.Contains("services.AddModulusOutbox<"));
            var registrations = $"{lines[start].Trim()} {lines[start + 1].Trim()}";
            lines.RemoveRange(start - 1, 4);
            lines.RemoveAll(line => line.Trim() == "using Modulus.Messaging;");
            filtered[index] = module with { Content = string.Join('\n', lines) };
            console.WriteLine($"Note: For '{moduleName}' to use its outbox and inbox, run modulus upgrade and add using Modulus.Messaging; and these registrations in {moduleName}Module.cs: {registrations} See {upgradeGuide}");
        }
        else if (fileSystem.FileExists(baseContext) && !fileSystem.ReadAllText(baseContext).Contains("Entries<OutboxMessage>"))
        {
            console.WriteLine($"Note: Events queued by domain event handlers are not stored until SaveChangesAsync in {baseContext} saves pending outbox rows. See {upgradeGuide}");
        }

        if (!fileSystem.FileExists(Path.Combine(solutionRoot, "src", "BuildingBlocks.Infrastructure", "Persistence", "UtcDateTimeConverter.cs")))
        {
            var index = filtered.FindIndex(o => o.RelativePath.EndsWith($"{moduleName}ReadOnlyDbContext.cs", StringComparison.Ordinal));
            var context = filtered[index];
            var lines = context.Content.Split('\n').ToList();
            lines.RemoveRange(lines.FindIndex(line => line.Contains("void ConfigureConventions(")), 6);
            lines.RemoveAll(line => line.Trim() == $"using {solutionName}.BuildingBlocks.Infrastructure.Persistence;");
            filtered[index] = context with { Content = string.Join('\n', lines) };
        }

        if (MissingPkcsVersion(Path.Combine(solutionRoot, "Directory.Packages.props")))
        {
            var index = filtered.FindIndex(o => o.RelativePath.EndsWith($"{moduleName}.Infrastructure.csproj", StringComparison.Ordinal));
            var project = filtered[index];
            var lines = project.Content.Split('\n').ToList();
            var pin = lines.FindIndex(line => line.Contains("PackageReference Include=\"System.Security.Cryptography.Pkcs\""));
            lines.RemoveRange(pin - 1, 2);
            filtered[index] = project with { Content = string.Join('\n', lines) };
            console.WriteLine($"Note: Directory.Packages.props has no version for System.Security.Cryptography.Pkcs, so '{moduleName}' is created without that security pin. To add it, declare a PackageVersion there and a PackageReference in {moduleName}.Infrastructure.csproj.");
        }

        var moduleRoot = Path.Combine("src", "Modules", moduleName);
        var plannedFiles = filtered
            .Select(output => (Output: output, FullPath: PathGuard.EnsureContained(solutionRoot, Path.Combine(moduleRoot, output.RelativePath))))
            .ToList();

        string[] nextSteps = [];
        if (web && (noEndpoints || hasDocuments))
        {
            var reason = FrontendSkipReason(moduleName, lower, noEndpoints);
            if (reason is null)
            {
                foreach (var output in engine.GenerateModuleWeb(options))
                    plannedFiles.Add((output, PathGuard.EnsureContained(solutionRoot, "web/" + output.RelativePath)));

                nextSteps =
                [
                    $"dotnet build          writes openapi/{solutionName}.WebApi_{lower}.json",
                    "npm run codegen       in web/: generates the client and the route tree",
                    $"Add a link to /{lower} in web/src/routes/__root.tsx",
                ];
            }
            else
            {
                console.WriteLine($"Note: No frontend files for '{moduleName}' because {reason}.");
            }
        }

        if (dryRun)
        {
            console.WriteLine($"Dry run — no files were written and no processes were run. The following would happen for module '{moduleName}':");

            foreach (var (_, fullPath) in plannedFiles)
            {
                console.WriteLine($"  create  {fullPath}");
            }

            var (hostCsprojPath, wouldAddHostReference) = PreviewHostProjectReference(solutionRoot, solutionName, moduleName);
            if (wouldAddHostReference)
            {
                console.WriteLine($"  edit    {hostCsprojPath}  -- add ProjectReference to {moduleName}.Infrastructure (required for module discovery)");
            }

            var csprojCount = plannedFiles.Count(p => p.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
            if (csprojCount > 0)
            {
                console.WriteLine($"  run     dotnet sln add  ({csprojCount} project(s), in {solutionRoot})");
            }

            console.WriteLine(!noRestore
                ? $"  run     dotnet restore  (in {solutionRoot})"
                : "  skip    dotnet restore  (--no-restore)");

            foreach (var step in nextSteps)
                console.WriteLine($"  next    {step}");

            console.WriteLine("Re-run without --dry-run to apply.");
            return 0;
        }

        var csprojEntries = new List<(string FullPath, bool IsTestProject)>();
        var fileCount = 0;

        foreach (var (output, fullPath) in plannedFiles)
        {
            var dir = fileSystem.GetDirectoryName(fullPath)
                ?? throw new InvalidOperationException($"Could not determine directory for path: {fullPath}");
            fileSystem.CreateDirectory(dir);
            fileSystem.WriteAllText(fullPath, output.Content);
            fileCount++;

            if (fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                csprojEntries.Add((fullPath, IsTestProjectOutput(output.RelativePath)));
            }
        }

        console.WriteLine($"Created module '{moduleName}' with {fileCount} files.");

        // Module discovery (ModuleRegistrationGenerator / HandlerRegistrationGenerator) scans the
        // host's *referenced assemblies* at compile time — adding the module to the .slnx alone
        // never makes the host build against it. Without this ProjectReference the module builds
        // but its ConfigureServices/handlers/endpoints never run.
        var hostReferenceAdded = AddHostProjectReference(solutionRoot, solutionName, moduleName);

        await AddProjectsToSolution(slnxPath, solutionRoot, moduleName, csprojEntries);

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

        console.WriteSuccess($"Module '{moduleName}' added successfully.");
        console.WriteLine($"  Projects: {csprojEntries.Count}");
        console.WriteLine($"  Endpoints: {(noEndpoints ? "Skipped" : "Included")}");
        console.WriteLine($"  Restore: {restoreStatus}");

        if (hostReferenceAdded)
        {
            console.WriteLine($"  Host wiring: added ProjectReference {solutionName}.WebApi -> {moduleName}.Infrastructure (required for module discovery)");
        }

        if (nextSteps.Length > 0)
        {
            console.WriteLine("Next steps for the frontend:");
            for (var i = 0; i < nextSteps.Length; i++)
                console.WriteLine($"  {i + 1}. {nextSteps[i]}");
        }

        return 0;
    }

    private static string? FrontendSkipReason(string name, string lower, bool noEndpoints)
    {
        if (noEndpoints)
            return "--no-endpoints leaves the module without a client";
        if (name.Any(c => !char.IsAsciiLetterOrDigit(c)) ||
            System.Text.RegularExpressions.Regex.IsMatch(name, "[0-9][a-z]"))
            return "the generated client requires ASCII letters and digits with no lowercase letter after a digit";
        if (name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft", StringComparison.Ordinal))
            return "module discovery skips assemblies starting with System or Microsoft";

        return lower switch
        {
            "api" => "the API uses that route prefix",
            "healthz" or "readyz" => "the host uses that route for health checks",
            "bin" or "obj" => "Git ignores folders with that name",
            "v1" => "the default OpenAPI document has no module suffix",
            _ => null,
        };
    }

    /// <summary>
    /// Read-only preview of what <see cref="AddHostProjectReference"/> would do, for
    /// <c>--dry-run</c>: same detection (file exists, well-formed XML, has a closing tag, not
    /// already referenced) but never writes and never emits warnings — a dry run should describe
    /// a clean plan, not the failure-path diagnostics of the real edit.
    /// </summary>
    private (string HostCsprojPath, bool WouldAdd) PreviewHostProjectReference(string solutionRoot, string solutionName, string moduleName)
    {
        var hostCsprojPath = Path.Combine(solutionRoot, "src", $"{solutionName}.WebApi", $"{solutionName}.WebApi.csproj");
        var infrastructureCsprojFileName = $"{moduleName}.Infrastructure.csproj";

        if (!fileSystem.FileExists(hostCsprojPath))
        {
            return (hostCsprojPath, false);
        }

        var content = fileSystem.ReadAllText(hostCsprojPath);

        try
        {
            _ = XDocument.Parse(content);
        }
        catch (XmlException)
        {
            return (hostCsprojPath, false);
        }

        if (!content.Contains("</Project>", StringComparison.Ordinal))
        {
            return (hostCsprojPath, false);
        }

        return (hostCsprojPath, !ProjectReferenceEditor.HasReferenceTo(content, infrastructureCsprojFileName));
    }

    /// <summary>
    /// Wires a <c>ProjectReference</c> from <c>&lt;Solution&gt;.WebApi.csproj</c> to the new
    /// module's Infrastructure project. Module discovery is compile-time over the host's
    /// referenced assemblies, so this reference — not the .slnx entry — is what makes the
    /// scaffolded module's <c>ConfigureServices</c>, handlers, and endpoints actually run.
    /// Uses the same XML-parsed, idempotent edit as <c>AddConsumerHandler</c>
    /// (<see cref="ProjectReferenceEditor"/>): detection inspects parsed <c>ProjectReference</c>
    /// elements so a repeat/repair run never double-wires. Failures here are reported as warnings
    /// rather than aborting — every module file has already been written to disk by this point,
    /// so failing the whole command would misreport a mostly-successful scaffold.
    /// </summary>
    private bool AddHostProjectReference(string solutionRoot, string solutionName, string moduleName)
    {
        var hostCsprojPath = Path.Combine(solutionRoot, "src", $"{solutionName}.WebApi", $"{solutionName}.WebApi.csproj");
        var infrastructureCsprojFileName = $"{moduleName}.Infrastructure.csproj";

        if (!fileSystem.FileExists(hostCsprojPath))
        {
            console.WriteError($"Warning: host project file was not found at '{hostCsprojPath}'. Add a ProjectReference to '{infrastructureCsprojFileName}' manually so the host discovers the module.");
            return false;
        }

        var content = fileSystem.ReadAllText(hostCsprojPath);

        try
        {
            _ = XDocument.Parse(content);
        }
        catch (XmlException ex)
        {
            console.WriteError($"Warning: '{hostCsprojPath}' is not well-formed XML ({ex.Message}); could not wire the module into the host. Add a ProjectReference to '{infrastructureCsprojFileName}' manually.");
            return false;
        }

        if (!content.Contains("</Project>", StringComparison.Ordinal))
        {
            console.WriteError($"Warning: '{hostCsprojPath}' has no closing </Project> tag; could not wire the module into the host.");
            return false;
        }

        if (ProjectReferenceEditor.HasReferenceTo(content, infrastructureCsprojFileName))
        {
            return false; // Already wired — e.g. re-running after a partially-completed prior run.
        }

        var relativeReference = $"..\\Modules\\{moduleName}\\src\\{moduleName}.Infrastructure\\{infrastructureCsprojFileName}";
        fileSystem.WriteAllText(hostCsprojPath, ProjectReferenceEditor.AddReference(content, relativeReference));
        return true;
    }

    private async Task AddProjectsToSolution(
        string slnxPath,
        string solutionRoot,
        string moduleName,
        List<(string FullPath, bool IsTestProject)> csprojEntries)
    {
        var fullSlnxPath = fileSystem.GetFullPath(slnxPath);

        foreach (var (csproj, isTestProject) in csprojEntries)
        {
            var solutionFolder = isTestProject
                ? $"/tests/Modules/{moduleName}/"
                : $"/src/Modules/{moduleName}/";

            // --include-references false: the .NET 10 SDK defaults to also adding every project the
            // csproj references, and files those into --solution-folder too. The module's
            // references (BuildingBlocks.*, its own layers) are either already in the solution or
            // added by this loop, so the default duplicated the four BuildingBlocks projects under
            // the first module's folder.
            var result = await processRunner.RunAsync(
                "dotnet",
                ["sln", fullSlnxPath, "add", csproj, "--solution-folder", solutionFolder, "--include-references", "false"],
                solutionRoot);

            if (result != 0)
            {
                console.WriteError($"Warning: Failed to add '{fileSystem.GetFileName(csproj)}' to solution.");
            }
        }
    }

    /// <summary>
    /// Classifies a module-relative template output path (e.g.
    /// <c>tests/Catalog.Tests.Unit/Catalog.Tests.Unit.csproj</c> vs.
    /// <c>src/Catalog.Domain/Catalog.Domain.csproj</c>) as a test project by checking whether its
    /// *first path segment* is "tests" — never by substring-matching the full absolute path.
    /// A raw <c>Contains("tests")</c> over the whole path misfiles a module whose name contains
    /// "tests" (e.g. "Contests") or any solution checked out under a directory whose name
    /// contains "tests", because the substring shows up outside the path segment that actually
    /// distinguishes src from tests.
    /// </summary>
    internal static bool IsTestProjectOutput(string moduleRelativePath)
    {
        var normalized = moduleRelativePath.Replace('\\', '/');
        var firstSlash = normalized.IndexOf('/');
        var firstSegment = firstSlash >= 0 ? normalized[..firstSlash] : normalized;
        return string.Equals(firstSegment, "tests", StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripApiReferencesFromArchTests(string content)
    {
        var lines = content.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        lines.RemoveAll(l => l.TrimStart().StartsWith("using") && l.Contains(".Api.Endpoints"));
        lines.RemoveAll(l => l.Contains("ApiAssembly"));

        RemoveTestMethod(lines, "Domain_should_not_depend_on_Api");
        RemoveTestMethod(lines, "Application_should_not_depend_on_Api");
        RemoveTestMethod(lines, "Infrastructure_should_not_depend_on_Api");

        return string.Join('\n', lines);
    }

    private bool PredatesModuleMessaging(string path)
    {
        if (!fileSystem.FileExists(path))
            return false;

        try
        {
            var package = XDocument.Parse(fileSystem.ReadAllText(path)).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "PackageVersion"
                    && string.Equals((string?)element.Attribute("Include"), "ModulusKit.Messaging", StringComparison.OrdinalIgnoreCase));
            var version = package?.Attribute("Version")?.Value ?? package?.Element("Version")?.Value;
            return int.TryParse(version?.Split('.')[0], out var major) && major < 5;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private bool MissingPkcsVersion(string path)
    {
        if (!fileSystem.FileExists(path))
            return false;

        try
        {
            return !XDocument.Parse(fileSystem.ReadAllText(path)).Descendants()
                .Any(element => element.Name.LocalName == "Import"
                    || element.Name.LocalName == "PackageVersion"
                    && string.Equals((string?)element.Attribute("Include"), "System.Security.Cryptography.Pkcs", StringComparison.OrdinalIgnoreCase));
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string StripModuleOpenApi(string content)
    {
        var lines = content.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        lines.RemoveAll(l => l.EndsWith(".BuildingBlocks.Infrastructure.OpenApi;", StringComparison.Ordinal));
        var registration = lines.FindIndex(l => l.Contains("AddModuleOpenApi("));
        if (registration >= 0)
        {
            lines.RemoveAt(registration);
            if (registration < lines.Count && string.IsNullOrWhiteSpace(lines[registration]))
                lines.RemoveAt(registration);
        }

        return string.Join('\n', lines);
    }

    internal static string StripApiReferencesFromModuleClass(string content)
    {
        var lines = StripModuleOpenApi(content).Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        lines.RemoveAll(l => l.TrimStart().StartsWith("using") && l.Contains(".Api.Endpoints"));

        // Replace ConfigureEndpoints body with a pass-through
        var methodIndex = lines.FindIndex(l => l.Contains("ConfigureEndpoints"));
        if (methodIndex >= 0)
        {
            // Find the opening brace of the method
            var openBrace = lines.FindIndex(methodIndex, l => l.Contains('{'));
            if (openBrace >= 0)
            {
                // Find the matching closing brace
                var braceCount = 0;
                var closeBrace = openBrace;
                for (var i = openBrace; i < lines.Count; i++)
                {
                    braceCount += lines[i].Count(c => c == '{');
                    braceCount -= lines[i].Count(c => c == '}');
                    if (braceCount <= 0 && lines[i].Contains('}'))
                    {
                        closeBrace = i;
                        break;
                    }
                }

                // Replace the body between braces with a pass-through
                var indent = "        ";
                var replacement = new List<string>
                {
                    lines[openBrace], // Keep the opening brace
                    $"{indent}return endpoints;",
                    lines[closeBrace] // Keep the closing brace
                };

                lines.RemoveRange(openBrace, closeBrace - openBrace + 1);
                lines.InsertRange(openBrace, replacement);
            }
        }

        return string.Join('\n', lines);
    }

    private static void RemoveTestMethod(List<string> lines, string methodName)
    {
        var startIndex = lines.FindIndex(l => l.Contains(methodName));
        if (startIndex < 0) return;

        var factIndex = startIndex;
        while (factIndex > 0 && !lines[factIndex].TrimStart().StartsWith("[Fact]"))
            factIndex--;

        var braceCount = 0;
        var endIndex = startIndex;
        for (var i = startIndex; i < lines.Count; i++)
        {
            braceCount += lines[i].Count(c => c == '{');
            braceCount -= lines[i].Count(c => c == '}');
            if (braceCount <= 0 && lines[i].Contains('}'))
            {
                endIndex = i;
                break;
            }
        }

        // Also remove any blank line after the method
        if (endIndex + 1 < lines.Count && string.IsNullOrWhiteSpace(lines[endIndex + 1]))
        {
            endIndex++;
        }

        lines.RemoveRange(factIndex, endIndex - factIndex + 1);
    }

    internal static string RemoveApiProjectReference(string csprojContent, string moduleName)
    {
        var lines = csprojContent.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        lines.RemoveAll(l => l.Contains("ProjectReference") && l.Contains($"{moduleName}.Api"));
        return string.Join('\n', lines);
    }
}
