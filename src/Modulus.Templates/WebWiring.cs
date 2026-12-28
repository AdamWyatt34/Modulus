using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Modulus.Templates;

public enum WebEditStatus { Applied, AlreadyWired, LeftAlone }

public sealed record WebEdit(WebEditStatus Status, string? Text = null, string? Reason = null, string? Version = null);

public static class WebWiring
{
    public const string StaticFiles = "app.UseStaticFiles();";
    public const string Fallbacks = """
        // Without the /api fallback, a mistyped API URL returns the page with a 200.
        app.MapFallback("/api/{**path}", () => Results.NotFound());
        app.MapFallbackToFile("index.html", new StaticFileOptions
        {
            OnPrepareResponse = page => page.Context.Response.Headers.CacheControl = "no-cache",
        }).AllowAnonymous(); // The page loads before anyone can log in; API endpoints keep their own rules.
        """;

    public const string Vite = """
        var web = builder.AddViteApp("web", "../../web")
            .WithReference(webapi)
            .WaitFor(webapi);

        webapi.PublishWithContainerFiles(web, "./wwwroot");
        """;

    public static string ProjectCall(string name) => $"builder.AddProject<Projects.{name}_WebApi>(\"webapi\")";
    public const string ProjectPrefix = "var webapi = ";
    public const string JavaScriptReference = """<PackageReference Include="Aspire.Hosting.JavaScript" />""";
    public static string JavaScriptVersion(string version) =>
        $"""<PackageVersion Include="Aspire.Hosting.JavaScript" Version="{version}" />""";

    public const string ContractCheck = """
        - name: Check OpenAPI documents are committed
          run: |
            git add --intent-to-add openapi
            git diff --exit-code -- openapi
        """;

    public const string NodeSteps = """
        - name: Setup Node
          uses: actions/setup-node@v4
          with:
            node-version: '26'
            cache: npm
            cache-dependency-path: web/package-lock.json

        - name: Install frontend packages
          working-directory: web
          run: npm ci

        - name: Verify frontend
          working-directory: web
          run: npm run verify
        """;

    public const string NodeStage = """
        FROM node:26-slim AS web
        WORKDIR /web

        COPY web/package.json web/package-lock.json ./
        RUN npm ci
        COPY web/ ./
        RUN npm run build
        """;
    public const string CopyDist = "COPY --from=web /web/dist ./wwwroot";

    private static WebEdit Already => new(WebEditStatus.AlreadyWired);
    private static WebEdit Leave(string reason) => new(WebEditStatus.LeftAlone, Reason: reason);

    public static WebEdit HostProgram(string text)
    {
        var file = new Document(text);
        if (file.Has(StaticFiles) && file.Has("""app.MapFallback("/api/{**path}", () => Results.NotFound());""") &&
            file.Has("""app.MapFallbackToFile("index.html", new StaticFileOptions"""))
            return Already;
        if (file.Invalid is { } invalid)
            return invalid;
        var code = Regex.Replace(text, @"(?m)^[^\S\n]*//.*", "");
        if (Regex.IsMatch(code, @"\b(UseStaticFiles|MapStaticAssets|UseFileServer|UseDefaultFiles|MapFallback\w*|UseSpa\w*)\s*\("))
            return Leave("it already serves static files or maps a fallback");

        var main = file.Find("var app = builder.Build();");
        var auth = file.Find("app.UseAuthentication();");
        var endpoints = file.Find("app.MapAllModuleEndpoints();");
        if (file.Error is { } error)
            return error;
        if ((file.CheckStatement(auth, main) ?? file.CheckStatement(endpoints, main)) is { } problem)
            return problem;

        auth.Before(StaticFiles);
        endpoints.After("\n" + Fallbacks);
        return file.Apply();
    }

    public static WebEdit AppHostProgram(string text, string name)
    {
        var file = new Document(text);
        if (file.Has("""var web = builder.AddViteApp("web", "../../web")""") &&
            file.Has("""webapi.PublishWithContainerFiles(web, "./wwwroot");"""))
            return Already;
        if (file.Invalid is { } invalid)
            return invalid;
        if (text.Contains("AddViteApp") || text.Contains("\"web\"") || Regex.IsMatch(text, @"\bvar\s+(web|webapi)\b"))
            return Leave("it already adds a Vite app or uses the name 'web' or 'webapi'");

        var call = ProjectCall(name);
        var project = file.Find(call, value => value.StartsWith(call, StringComparison.Ordinal));
        var run = file.Find("builder.Build().Run();");
        if (file.Error is { } error)
            return error;
        if ((file.CheckStatement(project, run) ?? file.CheckStatement(run, run)) is { } problem)
            return problem;

        project.Output = project.Output.Insert(project.Indent.Length, ProjectPrefix);
        run.Before(Vite);
        return file.Apply();
    }

    public static WebEdit AppHostProject(string text) => Package(text, false);
    public static WebEdit PackageVersions(string text) => Package(text, true);

    private static WebEdit Package(string text, bool central)
    {
        var file = new Document(text);
        var tag = central ? "PackageVersion" : "PackageReference";
        XElement[] packages;
        try
        {
            packages = XDocument.Parse(text, LoadOptions.SetLineInfo).Descendants()
                .Where(node => node.Name.LocalName == tag).ToArray();
        }
        catch (XmlException)
        {
            return file.Invalid ?? Leave("it is not well-formed XML");
        }

        var existing = packages.FirstOrDefault(node => (string?)node.Attribute("Include") == "Aspire.Hosting.JavaScript");
        if (existing != null)
            return Already with { Version = (string?)existing.Attribute("Version") };
        if (file.Invalid is { } invalid)
            return invalid;

        const string reference = """<PackageReference Include="Aspire.Hosting.AppHost" />""";
        const string pin = """<PackageVersion Include="Aspire.Hosting.AppHost" Version="..." />""";
        const string pattern = """^<PackageVersion Include="Aspire\.Hosting\.AppHost" Version="([^"]*)" />$""";
        var anchor = central ? file.Find(pin, value => Regex.IsMatch(value, pattern)) : file.Find(reference);
        if (file.Error is { } error)
            return error;
        if (!packages.Any(node => ((IXmlLineInfo)node).LineNumber == anchor.Number &&
                                  (string?)node.Attribute("Include") == "Aspire.Hosting.AppHost"))
            return Leave("the AppHost package line is not an active XML element");

        string? version = null;
        if (central)
        {
            version = Regex.Match(anchor.Value, pattern).Groups[1].Value;
            if (!Regex.IsMatch(version, @"^[0-9]+(?:\.[0-9]+){1,3}$"))
                return Leave("the AppHost version is not a plain version number");
            anchor.After(JavaScriptVersion(version));
        }
        else
        {
            anchor.After(JavaScriptReference);
        }

        return file.Apply() with { Version = version };
    }

    public static WebEdit CiWorkflow(string text)
    {
        var file = new Document(text);
        if (file.Has("git diff --exit-code -- openapi") && file.Has("run: npm run verify"))
            return Already;
        if (file.Invalid is { } invalid)
            return invalid;
        if (text.Contains("setup-node") || text.Contains("npm ") || text.Contains("git diff --exit-code"))
            return Leave("it already sets up Node or checks the OpenAPI documents");

        var test = file.Find("- name: Test");
        if (file.Error is { } error)
            return error;
        foreach (var line in file.Lines.Skip(test.Number))
        {
            if (line.Indent.Contains('\t') ||
                (line.Value.Length > 0 && !line.Value.StartsWith('#') &&
                 (line.Indent.Length < test.Indent.Length ||
                  (line.Indent.Length == test.Indent.Length && !line.Value.StartsWith("- ", StringComparison.Ordinal)))))
                return Leave("something other than further steps follows the Test step");
        }

        test.Before(ContractCheck);
        return file.Apply((text.EndsWith('\n') ? "" : test.End) + test.End + test.Block(NodeSteps));
    }

    public static WebEdit Dockerfile(string text)
    {
        var file = new Document(text);
        var web = file.Lines.Any(line => Regex.IsMatch(line.Value, @"(?i)^FROM\s+.+\s+AS\s+web$"));
        if (web && file.Has(CopyDist))
            return Already;
        if (file.Invalid is { } invalid)
            return invalid;
        if (web || Regex.IsMatch(text, @"(?i)--from=web\b|wwwroot"))
            return Leave("it already has a web stage or copies into wwwroot");

        var build = file.Find("FROM <image> AS build", value => Regex.IsMatch(value, @"(?i)^FROM\s+\S+\s+AS\s+build$"));
        var publish = file.Find("COPY --from=build /app/publish .");
        if (file.Error is { } error)
            return error;

        build.Before(NodeStage);
        publish.After(CopyDist);
        return file.Apply();
    }

    private sealed class Document
    {
        public Line[] Lines { get; }
        public WebEdit? Invalid { get; }
        public WebEdit? Error { get; private set; }

        public Document(string text)
        {
            if (text.Contains('\uFFFD'))
                Invalid = Leave("it is not valid UTF-8");

            var first = text.IndexOf('\n');
            var fallback = first > 0 && text[first - 1] == '\r' ? "\r\n" : "\n";
            Lines = Regex.Matches(text, @"[^\n]*(?:\n|$)")
                .Select((match, index) => new Line(match.Value, index + 1, fallback)).ToArray();
        }

        public bool Has(string anchor) => Lines.Any(line => line.Value == anchor);

        public Line Find(string anchor, Func<string, bool>? matches = null)
        {
            var found = Lines.Where(line => matches?.Invoke(line.Value) ?? line.Value == anchor).ToArray();
            if (found.Length != 1)
                Error ??= Leave($"the line '{anchor}' appears {found.Length} times, not once");
            return found.FirstOrDefault() ?? Lines[0];
        }

        public WebEdit? CheckStatement(Line line, Line main)
        {
            var previous = Lines.Take(line.Number - 1).LastOrDefault(item =>
                item.Value.Length > 0 && !item.Value.StartsWith("//", StringComparison.Ordinal) &&
                !Regex.IsMatch(item.Value, @"^#(?:end)?region\b"));
            if (line.Indent != main.Indent || Lines.Any(item => item.Value.StartsWith("/*", StringComparison.Ordinal)) ||
                (previous != null && (previous.Value.StartsWith('#') || !Regex.IsMatch(previous.Value, @"[;}]\s*(?://.*)?$"))))
                return Leave($"could not confirm that the line '{line.Value}' is a top-level statement");
            return null;
        }

        public WebEdit Apply(string suffix = "") =>
            new(WebEditStatus.Applied, string.Concat(Lines.Select(line => line.Output)) + suffix);
    }

    private sealed class Line(string original, int number, string fallback)
    {
        public int Number => number;
        public string Value { get; } = original.Trim();
        public string Indent { get; } = Regex.Match(original, @"^[ \t]*").Value;
        public string End { get; } = original.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" :
            original.EndsWith('\n') ? "\n" : fallback;
        public string Output { get; set; } = original;

        public string Block(string block) => string.Concat(block.ReplaceLineEndings("\n").Split('\n')
            .Select(value => (value.Length == 0 ? "" : Indent + value) + End));

        public void Before(string block) => Output = Block(block) + End + Output;
        public void After(string block) => Output += (Output.EndsWith('\n') ? "" : End) + Block(block);
    }
}
