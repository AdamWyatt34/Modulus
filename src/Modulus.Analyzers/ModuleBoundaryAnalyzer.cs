using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Modulus.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ModuleBoundaryAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> KnownLayers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Domain",
        "Application",
        "Infrastructure",
        "Integration",
        "Api");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(DiagnosticDescriptors.ModuleBoundaryViolation);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext =>
        {
            var moduleInfo = ParseModuleInfo(compilationContext.Compilation.AssemblyName);
            if (moduleInfo is null)
                return;

            // Scaffolded module projects are named "{Module}.{Layer}" (e.g. "Orders.Domain") while
            // their namespaces carry the solution prefix ("EShop.Orders.Domain"). The prefix isn't
            // in the assembly name, so recover it from the namespaces the project declares.
            if (moduleInfo.Prefix.Length == 0)
            {
                var inferred = InferPrefixFromNamespaces(
                    compilationContext.Compilation.Assembly.GlobalNamespace, moduleInfo.ModuleName, moduleInfo.Layer);
                moduleInfo = new ModuleInfo(inferred ?? string.Empty, moduleInfo.ModuleName, moduleInfo.Layer);
            }

            compilationContext.RegisterSyntaxNodeAction(
                ctx => AnalyzeUsingDirective(ctx, moduleInfo),
                SyntaxKind.UsingDirective);
        });
    }

    private static void AnalyzeUsingDirective(
        SyntaxNodeAnalysisContext context,
        ModuleInfo moduleInfo)
    {
        var usingDirective = (UsingDirectiveSyntax)context.Node;
        var usingName = usingDirective.Name?.ToString();

        if (usingName is null)
            return;

        if (IsModuleBoundaryViolation(StripGlobalPrefix(usingName), moduleInfo))
        {
            var diagnostic = Diagnostic.Create(
                DiagnosticDescriptors.ModuleBoundaryViolation,
                usingDirective.GetLocation(),
                moduleInfo.ModuleName,
                usingName);

            context.ReportDiagnostic(diagnostic);
        }
    }

    private static string StripGlobalPrefix(string namespaceName) =>
        namespaceName.StartsWith("global::", StringComparison.Ordinal)
            ? namespaceName.Substring("global::".Length)
            : namespaceName;

    internal static bool IsModuleBoundaryViolation(string namespaceName, ModuleInfo moduleInfo)
    {
        string afterPrefix;
        if (moduleInfo.Prefix.Length == 0)
        {
            // Un-prefixed solution: namespaces are "{Module}.{Layer}..." directly.
            afterPrefix = namespaceName;
        }
        else
        {
            // Must start with the same prefix
            if (!namespaceName.StartsWith(moduleInfo.Prefix + ".", StringComparison.Ordinal))
                return false;

            afterPrefix = namespaceName.Substring(moduleInfo.Prefix.Length + 1);
        }

        // Allow BuildingBlocks — require a dot-or-end boundary so a decoy like
        // "BuildingBlocksEvil" (which merely prefix-matches "BuildingBlocks") is not exempted.
        if (afterPrefix == "BuildingBlocks" || afterPrefix.StartsWith("BuildingBlocks.", StringComparison.Ordinal))
            return false;

        // Allow our own module
        if (afterPrefix.StartsWith(moduleInfo.ModuleName + ".", StringComparison.Ordinal)
            || afterPrefix == moduleInfo.ModuleName)
            return false;

        // Parse the other module name from the remaining namespace
        var dotIndex = afterPrefix.IndexOf('.');
        if (dotIndex < 0)
            return false; // Just a module name without a layer — not a violation

        var otherModule = afterPrefix.Substring(0, dotIndex);
        var afterModule = afterPrefix.Substring(dotIndex + 1);

        // Allow Integration references
        if (afterModule == "Integration" || afterModule.StartsWith("Integration.", StringComparison.Ordinal))
            return false;

        // Check if the layer after the other module name is a known layer
        var layerDot = afterModule.IndexOf('.');
        var layer = layerDot >= 0 ? afterModule.Substring(0, layerDot) : afterModule;

        if (KnownLayers.Contains(layer) && layer != "Integration")
            return true;

        return false;
    }

    internal static ModuleInfo? ParseModuleInfo(string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
            return null;

        var parts = assemblyName!.Split('.');
        if (parts.Length < 2)
            return null;

        var lastPart = parts[parts.Length - 1];
        if (!KnownLayers.Contains(lastPart))
            return null;

        // Test projects aren't modules: "EShop.Tests.Integration" or "Orders.Tests.Integration"
        // end in a layer name, but "Tests" is not a module, and a cross-module integration or
        // architecture suite references every module on purpose.
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i] is "Tests" or "Test")
                return null;
        }

        var moduleName = parts[parts.Length - 2];
        var prefix = string.Join(".", parts.Take(parts.Length - 2));

        // An empty prefix ("Orders.Domain", the scaffold's project naming) is valid: the analyzer
        // recovers the prefix from the compilation's namespaces (see InferPrefixFromNamespaces).
        return new ModuleInfo(prefix, moduleName, lastPart);
    }

    /// <summary>
    /// Finds the namespace prefix in front of "{module}.{layer}" among the namespaces this
    /// compilation declares (e.g. "EShop" from "EShop.Orders.Application.Commands"). Returns the
    /// most common prefix, or <c>null</c> when no declared namespace contains "{module}.{layer}"
    /// with something in front of it.
    /// </summary>
    internal static string? InferPrefixFromNamespaces(INamespaceSymbol globalNamespace, string moduleName, string layer)
    {
        var marker = "." + moduleName + "." + layer;
        var counts = new System.Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new System.Collections.Generic.Stack<INamespaceSymbol>();
        stack.Push(globalNamespace);

        while (stack.Count > 0)
        {
            var ns = stack.Pop();
            foreach (var child in ns.GetNamespaceMembers())
            {
                // Only namespaces this compilation declares, not ones from referenced assemblies.
                if (!child.Locations.Any(l => l.IsInSource))
                    continue;

                var name = child.ToDisplayString();
                var index = name.IndexOf(marker, StringComparison.Ordinal);
                if (index > 0)
                {
                    var end = index + marker.Length;
                    if (end == name.Length || name[end] == '.')
                    {
                        var prefix = name.Substring(0, index);
                        counts[prefix] = counts.TryGetValue(prefix, out var c) ? c + 1 : 1;
                    }
                }

                stack.Push(child);
            }
        }

        return counts.Count == 0 ? null : counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
    }

    internal sealed class ModuleInfo(string prefix, string moduleName, string layer)
    {
        public string Prefix { get; } = prefix;
        public string ModuleName { get; } = moduleName;
        public string Layer { get; } = layer;
    }
}
