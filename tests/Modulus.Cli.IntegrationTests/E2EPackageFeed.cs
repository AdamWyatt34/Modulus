namespace Modulus.Cli.IntegrationTests;

/// <summary>
/// Points scaffolds at SDK 10 and at the feed packed by <c>scripts/New-E2EFeed.ps1</c>, or at nuget.org
/// when no feed is set.
/// </summary>
internal static class E2EPackageFeed
{
    /// <summary>
    /// Pins SDK 10 in the workspace. Returns the version for the local feed when both
    /// MODULUS_E2E_FEED and MODULUS_E2E_PACKAGE_VERSION are set, otherwise null for nuget.org.
    /// </summary>
    public static string? Configure(string workspaceRoot)
    {
        File.WriteAllText(
            Path.Combine(workspaceRoot, "global.json"),
            """{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }""");

        // Paths inherited from dotnet test can hang SDK 10 by loading targets from the test SDK.
        Environment.SetEnvironmentVariable("MSBuildSDKsPath", null);
        Environment.SetEnvironmentVariable("MSBuildExtensionsPath", null);

        var feed = Environment.GetEnvironmentVariable("MODULUS_E2E_FEED");
        var version = Environment.GetEnvironmentVariable("MODULUS_E2E_PACKAGE_VERSION");

        if (string.IsNullOrWhiteSpace(feed) || string.IsNullOrWhiteSpace(version))
            return null;

        // <clear /> isolates the scaffold from user/machine-level package sources so the
        // test resolves ModulusKit.* deterministically from the local feed.
        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local-e2e" value="{feed}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
            </configuration>
            """;

        File.WriteAllText(Path.Combine(workspaceRoot, "nuget.config"), nugetConfig);
        return version;
    }
}
