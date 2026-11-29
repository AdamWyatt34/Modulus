using System.Reflection;
using NetArchTest.Rules;
using Shouldly;
using Xunit;
using SampleApp.Notifications.Api.Endpoints;
using SampleApp.Notifications.Infrastructure.Persistence;

namespace SampleApp.Notifications.Tests.Architecture;

public class LayerDependencyTests
{
    private static readonly Assembly DomainAssembly = Notifications.Domain.AssemblyReference.Assembly;
    private static readonly Assembly ApplicationAssembly = Notifications.Application.AssemblyReference.Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(NotificationsDbContext).Assembly;
    private static readonly Assembly ApiAssembly = typeof(NotificationsEndpointRegistration).Assembly;

    private static readonly string RootNamespace = "SampleApp";
    private static readonly string ModuleName = "Notifications";

    // ── Domain layer isolation ──────────────────────────────────────────

    [Fact]
    public void Domain_should_not_depend_on_Application()
    {
        Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Application")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    [Fact]
    public void Domain_should_not_depend_on_Infrastructure()
    {
        Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Infrastructure")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    [Fact]
    public void Domain_should_not_depend_on_Api()
    {
        Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Api")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    [Fact]
    public void Domain_should_not_depend_on_other_modules()
    {
        AssertNoCrossModuleDependencies(DomainAssembly);
    }

    // ── Application layer isolation ─────────────────────────────────────

    [Fact]
    public void Application_should_not_depend_on_Infrastructure()
    {
        Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Infrastructure")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    [Fact]
    public void Application_should_not_depend_on_Api()
    {
        Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Api")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    [Fact]
    public void Application_should_not_depend_on_other_modules()
    {
        AssertNoCrossModuleDependencies(ApplicationAssembly);
    }

    // ── Infrastructure layer isolation ──────────────────────────────────

    [Fact]
    public void Infrastructure_should_not_depend_on_Api()
    {
        // Exclude the module registration class — it acts as the composition root
        // and is the only Infrastructure type allowed to reference Api.
        Types.InAssembly(InfrastructureAssembly)
            .That()
            .DoNotHaveNameEndingWith("Module")
            .ShouldNot()
            .HaveDependencyOn($"{RootNamespace}.{ModuleName}.Api")
            .GetResult()
            .IsSuccessful
            .ShouldBeTrue();
    }

    // ── Cross-module isolation ──────────────────────────────────────────

    [Fact]
    public void No_module_should_reference_other_module_internals()
    {
        AssertNoCrossModuleDependencies(DomainAssembly);
        AssertNoCrossModuleDependencies(ApplicationAssembly);
        AssertNoCrossModuleDependencies(InfrastructureAssembly);
        AssertNoCrossModuleDependencies(ApiAssembly);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static readonly string[] ModuleInternalLayers = ["Domain", "Application", "Infrastructure", "Api"];

    /// <summary>
    /// Verifies that the given assembly does not reference another module's Domain, Application,
    /// Infrastructure, or Api assembly. Only cross-module Integration references are permitted.
    /// Works with both "{Module}.{Layer}" (the scaffold's project naming) and
    /// "{Root}.{Module}.{Layer}" assembly names.
    /// </summary>
    private static void AssertNoCrossModuleDependencies(Assembly assembly)
    {
        foreach (var referenced in assembly.GetReferencedAssemblies())
        {
            if (referenced.Name is null) continue;

            var name = referenced.Name.StartsWith(RootNamespace + ".", StringComparison.Ordinal)
                ? referenced.Name[(RootNamespace.Length + 1)..]
                : referenced.Name;

            var parts = name.Split('.');
            if (parts.Length != 2) continue;

            var (otherModule, layer) = (parts[0], parts[1]);
            if (otherModule == ModuleName || otherModule == "BuildingBlocks") continue;
            if (!ModuleInternalLayers.Contains(layer)) continue; // Integration (or not a module layer)

            Assert.Fail(
                $"Assembly '{assembly.GetName().Name}' has a forbidden reference to '{referenced.Name}'. " +
                "Only cross-module Integration references are allowed.");
        }
    }
}
