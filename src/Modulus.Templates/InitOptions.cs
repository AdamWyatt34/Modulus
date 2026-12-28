using System.Reflection;

namespace Modulus.Templates;

/// <summary>
/// Options for scaffolding a new solution via <c>modulus init</c>.
/// </summary>
public sealed record InitOptions
{
    /// <summary>
    /// The PascalCase name of the solution (e.g. "EShop").
    /// </summary>
    public required string SolutionName { get; init; }

    /// <summary>
    /// Whether to include .NET Aspire orchestration projects.
    /// </summary>
    public bool IncludeAspire { get; init; }

    /// <summary>
    /// The messaging transport selected at init ("inmemory", "rabbitmq", or "azureservicebus").
    /// With <see cref="IncludeAspire"/>, "rabbitmq" adds a RabbitMQ container resource to the
    /// AppHost; "azureservicebus" is an external cloud resource and adds nothing locally.
    /// </summary>
    public string Transport { get; init; } = "inmemory";

    /// <summary>
    /// The version of ModulusKit packages to reference in Directory.Packages.props.
    /// Defaults to the CLI's own assembly version so scaffolded solutions always match the installed CLI.
    /// </summary>
    public string ModulusKitVersion { get; init; } = ResolveDefaultVersion();

    /// <summary>
    /// Opt-in CI provider to scaffold a workflow for (currently only <c>"github"</c> is
    /// supported). <c>null</c> (the default) scaffolds no CI workflow.
    /// </summary>
    public string? Ci { get; init; }

    /// <summary>
    /// Whether to scaffold a multi-stage <c>Dockerfile</c> (and matching <c>.dockerignore</c>)
    /// building the host <c>{SolutionName}.WebApi</c> project. Opt-in; defaults to <c>false</c>.
    /// </summary>
    public bool IncludeDockerfile { get; init; }

    public bool IncludeWeb { get; init; }

    private static string ResolveDefaultVersion()
    {
        var version = typeof(InitOptions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        // Strip the +commitHash suffix if present (e.g. "1.2.0+abc123" → "1.2.0")
        if (version is not null)
        {
            var plusIndex = version.IndexOf('+');
            if (plusIndex >= 0)
            {
                version = version[..plusIndex];
            }
        }

        return version ?? "1.0.0";
    }
}
