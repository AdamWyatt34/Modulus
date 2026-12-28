using System.Text.RegularExpressions;
using Modulus.Cli.Infrastructure;
using Modulus.Templates;

namespace Modulus.Cli.Handlers;

public sealed class AddWebHandler(
    IFileSystem fileSystem,
    IProcessRunner processRunner,
    IConsoleOutput console,
    SolutionFinder solutionFinder)
{
    private sealed record Target(string Relative, string Path, string? Original, WebEdit Edit);

    public async Task<int> ExecuteAsync(string? solutionPath, bool dryRun = false, bool noRestore = false)
    {
        var solution = solutionFinder.ResolveSolutionPath(solutionPath, fileSystem.GetCurrentDirectory());
        if (solution is null)
            return Fail(solutionFinder.DescribeResolutionFailure(solutionPath));

        var root = fileSystem.GetDirectoryName(fileSystem.GetFullPath(solution))
            ?? throw new InvalidOperationException($"Could not determine directory for path: {solution}");
        var name = SolutionFinder.GetSolutionName(solution);
        if (!solutionFinder.IsModulusSolution(root, name))
            return Fail($"The solution at '{root}' does not appear to be a Modulus solution (Program.cs not found in {name}.WebApi).");

        string Resolve(string path) => PathGuard.EnsureContained(root, path);
        var web = Resolve("web");
        if (fileSystem.FileExists(web) || (fileSystem.DirectoryExists(web) &&
            (fileSystem.GetDirectories(web).Count > 0 || fileSystem.GetFiles(web, "*", SearchOption.TopDirectoryOnly).Count > 0)))
            return Fail($"'{web}' already exists and is not empty. Move or rename it, then run add-web again. If an earlier add-web run stopped part-way, delete what it created in that folder instead.");

        const string documents = "src/BuildingBlocks.Infrastructure/OpenApi/ModuleOpenApiExtensions.cs";
        if (!fileSystem.FileExists(Resolve(documents)))
            return Fail($"'{name}' has no per-module OpenAPI documents ({documents} was not found). The frontend generates its API clients from them. Solutions created with ModulusKit 4.1.0 or later have them. Nothing was changed.");

        var api = $"src/{name}.WebApi";
        var wwwroot = Resolve($"{api}/wwwroot");
        var hasRoot = fileSystem.DirectoryExists(wwwroot);
        var files = new TemplateEngine().GenerateWeb(name)
            .Where(file => !hasRoot || file.RelativePath.StartsWith("web/", StringComparison.Ordinal))
            .OrderBy(file => file.RelativePath.EndsWith("/.gitkeep", StringComparison.Ordinal))
            .Select(file => (Path: Resolve(file.RelativePath), file.Content)).ToList();

        Target Inspect(string relative, Func<string, WebEdit> edit)
        {
            var path = Resolve(relative);
            var original = fileSystem.FileExists(path) ? fileSystem.ReadAllText(path) : null;
            return new Target(relative, path, original, original == null
                ? new WebEdit(WebEditStatus.LeftAlone, Reason: "the file was not found")
                : edit(original));
        }

        var aspire = $"aspire/{name}.AppHost";
        Target[] app = fileSystem.DirectoryExists(Resolve(aspire))
            ? [
                Inspect("Directory.Packages.props", WebWiring.PackageVersions),
                Inspect($"{aspire}/{name}.AppHost.csproj", WebWiring.AppHostProject),
                Inspect($"{aspire}/Program.cs", text => WebWiring.AppHostProgram(text, name)),
            ]
            : [];
        var blocker = app.FirstOrDefault(target => target.Edit.Status == WebEditStatus.LeftAlone);
        var restore = blocker == null && app.Any(target => target.Edit.Status == WebEditStatus.Applied);
        var host = Inspect($"{api}/Program.cs", WebWiring.HostProgram);
        var exposesFiles = host.Edit.Status == WebEditStatus.Applied && hasRoot &&
            fileSystem.GetFiles(wwwroot, "*", SearchOption.AllDirectories).Any(path => fileSystem.GetFileName(path) != ".gitkeep");
        var ci = Inspect(".github/workflows/ci.yml", WebWiring.CiWorkflow);
        var docker = Inspect("Dockerfile", WebWiring.Dockerfile);
        var launch = $"{api}/Properties/launchSettings.json";
        var settings = fileSystem.FileExists(Resolve(launch)) ? fileSystem.ReadAllText(Resolve(launch)) : null;

        if (dryRun)
            console.WriteLine($"Dry run \u2014 no files were written and no processes were run. The frontend for '{name}' would be created at {web}:");
        if (exposesFiles)
            console.WriteLine($"Note: {api}/wwwroot already holds files. Once static files are served, anyone can download them without logging in.");

        foreach (var file in files)
        {
            if (dryRun)
                console.WriteLine($"  create  {file.Path}");
            else
            {
                fileSystem.CreateDirectory(fileSystem.GetDirectoryName(file.Path)!);
                fileSystem.WriteAllText(file.Path, file.Content);
            }
        }

        if (!dryRun)
            console.WriteLine($"Created the frontend at '{web}' with {files.Count - (hasRoot ? 0 : 1)} files.");

        foreach (var target in app)
            Apply(target, dryRun, blocker);
        Apply(host, dryRun);
        if (ci.Original != null)
            Apply(ci, dryRun);
        if (docker.Original != null)
            Apply(docker, dryRun);

        if (dryRun)
        {
            if (noRestore)
                console.WriteLine("  skip    dotnet restore / npm install / npm run codegen  (--no-restore)");
            else
            {
                if (restore)
                    console.WriteLine($"  run     dotnet restore  (in {root})");
                InitHandler.PreviewFrontend(console, web);
            }
        }

        if (blocker != null)
        {
            var aspireVersion = app[0].Edit.Version;
            var hint = aspireVersion == null ? ", with APPHOST_VERSION replaced by that version" : "";
            Manual(blocker,
                ($"After the AppHost version in Directory.Packages.props{hint}", WebWiring.JavaScriptVersion(aspireVersion ?? "APPHOST_VERSION")),
                ($"After the AppHost package in {app[1].Relative}", WebWiring.JavaScriptReference),
                ($"Keep any chained calls and prefix the project call in {app[2].Relative}", WebWiring.ProjectPrefix + WebWiring.ProjectCall(name)),
                ("Before builder.Build().Run()", WebWiring.Vite));
        }

        Manual(host, ("Before app.UseAuthentication()", WebWiring.StaticFiles),
            ("After app.MapAllModuleEndpoints()", WebWiring.Fallbacks));
        if (ci.Original != null)
            Manual(ci, ("Before the Test step", WebWiring.ContractCheck), ("At the end of the steps", WebWiring.NodeSteps));
        if (docker.Original != null)
            Manual(docker, ("Before the build stage", WebWiring.NodeStage),
                ("After COPY --from=build /app/publish .", WebWiring.CopyDist));

        if (Regex.IsMatch(host.Original ?? "", "MapGet\\(\\s*\"/\"\\s*,"))
            console.WriteLine($"Note: {host.Relative} maps its own '/' endpoint, so the frontend's page does not appear at '/'.");
        if (settings != null && !Regex.IsMatch(settings, @"http://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::\]|[*+]):5000(?!\d)"))
        {
            var address = Regex.Match(settings, @"http://[^"";\s]+");
            var detail = address.Success ? address.Value : "no http:// address";
            console.WriteLine($"Note: the API does not listen on http://localhost:5000 ({launch} has {detail}). Change that address in web/vite.config.ts, or 'npm run dev' cannot reach the API.");
        }

        if (dryRun)
        {
            console.WriteLine("Re-run without --dry-run to apply.");
            return 0;
        }

        var restoreStatus = "Skipped (--no-restore)";
        if (restore && !noRestore)
        {
            try
            {
                var exit = await processRunner.RunAsync("dotnet", ["restore"], root);
                restoreStatus = exit == 0 ? "OK" : $"Failed (exit code {exit})";
                if (exit != 0)
                    console.WriteError($"Warning: dotnet restore failed with exit code {exit}. Run it manually.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                console.WriteError($"Warning: could not start dotnet restore: {ex.Message}");
                restoreStatus = "Failed (could not start)";
            }
        }

        var frontend = await InitHandler.InstallFrontendAsync(processRunner, console, web, noRestore);
        var appStatus = app.Length == 0 ? "Not found" : blocker != null ? "Left alone" :
            !restore ? "Already wired" : app[0].Edit.Version is { } version
                ? $"Edited (Aspire.Hosting.JavaScript {version})" : "Edited";
        console.WriteSuccess($"Frontend added to '{name}'.");
        console.WriteLine($"  Host: {(host.Original == null ? "Left alone" : Status(host))}");
        console.WriteLine($"  AppHost: {appStatus}");
        console.WriteLine($"  CI: {Status(ci)}");
        console.WriteLine($"  Dockerfile: {Status(docker)}");
        if (restore)
            console.WriteLine($"  Restore: {restoreStatus}");
        console.WriteLine($"  Frontend: {frontend}");
        console.WriteLine("Next steps:");
        var install = frontend == "OK" ? "" : "'npm install', ";
        console.WriteLine($"  1. Run 'dotnet build', then {install}'npm run codegen' and 'npm run verify' in web/");
        console.WriteLine("  2. Commit openapi/, web/ and the edited files. add-web makes no commit.");
        return 0;
    }

    private int Fail(string message)
    {
        console.WriteError(message);
        return 1;
    }

    private static string Status(Target target) => target.Edit.Status switch
    {
        WebEditStatus.Applied => "Edited",
        WebEditStatus.AlreadyWired => "Already wired",
        _ => target.Original == null ? "Not found" : "Left alone",
    };

    private void Apply(Target target, bool dryRun, Target? blocker = null)
    {
        if (blocker != null || target.Edit.Status == WebEditStatus.LeftAlone)
        {
            if (dryRun)
            {
                var reason = blocker == null || target == blocker ? target.Edit.Reason : $"{blocker.Relative} was left alone";
                console.WriteLine($"  leave   {target.Path}  -- {reason}");
            }
        }
        else if (target.Edit.Status == WebEditStatus.Applied)
        {
            if (dryRun)
                console.WriteLine($"  edit    {target.Path}");
            else
                fileSystem.WriteAllText(target.Path, target.Edit.Text!);
        }
    }

    private void Manual(Target target, params (string Where, string Block)[] instructions)
    {
        if (target.Edit.Status != WebEditStatus.LeftAlone)
            return;

        console.WriteLine($"Note: {target.Relative} was left alone: {target.Edit.Reason}. To finish by hand, add:");
        foreach (var (where, block) in instructions)
        {
            console.WriteLine($"    {where}:");
            foreach (var line in block.ReplaceLineEndings("\n").Split('\n'))
                console.WriteLine($"    {line}");
        }
    }
}
