# Prerequisites & Installation

Modulus is a .NET global tool that scaffolds production-ready modular monolith solutions. This page covers everything you need to install and start using the CLI.

## Prerequisites

### .NET 10 SDK

Install the .NET 10 SDK to run `ModulusKit.Cli` and build the solutions it generates.

[Download .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

Verify your installation:

```bash
dotnet --version
# 10.0.100 or later
```

### Supported frameworks

From 5.0.0, the seven `ModulusKit.*` runtime libraries (Mediator, Mediator.Abstractions, Messaging, Messaging.Abstractions, Messaging.RabbitMq, Messaging.AzureServiceBus and Testing) target `net10.0` and `net11.0`.

- **.NET 8** projects must stay on 4.3.0, the last version with a `net8.0` build. It receives no further fixes.
- **.NET 10** projects keep the 10.0.16 dependency floors for EF Core and `Microsoft.Extensions.*`.
- **.NET 11** projects get the `net11.0` build with `Microsoft.Extensions.*` 11.0.1. `ModulusKit.Messaging`, `ModulusKit.Messaging.RabbitMq`, `ModulusKit.Messaging.AzureServiceBus` and `ModulusKit.Testing` depend on EF Core 11.0.1. Upgrade every EF Core package to 11.x, including providers. Restore can silently pair a 10.x provider with EF Core 11 unless you also reference `Microsoft.EntityFrameworkCore` 10.x directly.

Scaffolded solutions target `net10.0`. To move one to .NET 11, install the .NET 11 SDK and make these edits:

1. Set `TargetFramework` to `net11.0` in `Directory.Build.props`.
2. In `Directory.Packages.props`, raise every package on 10.0.x to its matching 11.0.x version. That includes `System.Security.Cryptography.Pkcs`: restore fails with NU1605 if it stays on 10.0.x.
3. In the same file, raise `Microsoft.OpenApi` to 3.11.0 or a later 3.x version.
4. In `BuildingBlocks.Application.csproj`, delete the `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions` references. .NET 11 includes both, and the build warns with NU1510 while they stay.
5. If you generated a Dockerfile or CI workflow, update the .NET version in each to 11.

### Node.js (optional)

For the [React frontend](/frontend/), install Node.js 22.22 or later in the 22 line, 24, or 26 and later with npm.

### Docker (optional)

The generated solution includes integration tests powered by [Testcontainers](https://dotnet.testcontainers.org/). If you plan to run integration tests locally, you need Docker Desktop or a compatible container runtime.

::: tip Not required for getting started
Docker is only needed for integration tests. You can scaffold solutions, build, and run unit tests without it.
:::

## Installation

Install the Modulus CLI as a .NET global tool:

```bash
dotnet tool install --global ModulusKit.Cli
```

## Verify Installation

After installation, confirm the CLI is available:

```bash
modulus version
```

This outputs the installed version of Modulus. If you receive a "command not found" error, ensure that the .NET global tools directory is on your `PATH`.

::: info .NET global tools path
The default global tools directory is:
- **Windows**: `%USERPROFILE%\.dotnet\tools`
- **macOS / Linux**: `$HOME/.dotnet/tools`

Add the appropriate path to your shell profile if it is not already present.
:::

## Update

To update to the latest version:

```bash
dotnet tool update --global ModulusKit.Cli
```

## Uninstall

To remove Modulus:

```bash
dotnet tool uninstall --global ModulusKit.Cli
```

## AI Coding Agents (optional)

The Modulus repository includes a skill that teaches coding agents such as Claude Code how to work in a ModulusKit solution. It covers the CLI, handlers, persistence, messaging, tests, the frontend and upgrades. Install it from your solution's root:

```bash
npx skills add adamwyatt34/Modulus --skill moduluskit
```

The installer needs Node.js and asks which agents to install the skill for. To install it by hand, copy the [`moduluskit` folder](https://github.com/adamwyatt34/Modulus/tree/main/.claude/skills/moduluskit) to `.claude/skills/` in your solution. Commit the folder so your whole team gets it, and install it again after you upgrade ModulusKit.

## NuGet Packages

Modulus ships as a CLI tool plus a set of companion library packages. The CLI automatically references the correct packages when scaffolding a solution, so you do not need to install them manually.

| Package | Description |
| --- | --- |
| [`ModulusKit.Cli`](https://www.nuget.org/packages/ModulusKit.Cli) | CLI tool for scaffolding modular monolith solutions |
| [`ModulusKit.Mediator`](https://www.nuget.org/packages/ModulusKit.Mediator) | CQRS mediator with pipeline behaviors and Result pattern |
| [`ModulusKit.Mediator.Abstractions`](https://www.nuget.org/packages/ModulusKit.Mediator.Abstractions) | Mediator interfaces, Result types, and pipeline contracts |
| [`ModulusKit.Messaging`](https://www.nuget.org/packages/ModulusKit.Messaging) | Messaging core with in-memory transport, transactional outbox, and inbox |
| [`ModulusKit.Messaging.RabbitMq`](https://www.nuget.org/packages/ModulusKit.Messaging.RabbitMq) | RabbitMQ transport for ModulusKit.Messaging |
| [`ModulusKit.Messaging.AzureServiceBus`](https://www.nuget.org/packages/ModulusKit.Messaging.AzureServiceBus) | Azure Service Bus transport for ModulusKit.Messaging |
| [`ModulusKit.Messaging.Abstractions`](https://www.nuget.org/packages/ModulusKit.Messaging.Abstractions) | Messaging interfaces and integration event contracts |
| [`ModulusKit.Generators`](https://www.nuget.org/packages/ModulusKit.Generators) | Roslyn source generators for handler registration and module discovery |
| [`ModulusKit.Analyzers`](https://www.nuget.org/packages/ModulusKit.Analyzers) | Roslyn analyzers enforcing modular architecture (MOD001–MOD005) |
| [`ModulusKit.Testing`](https://www.nuget.org/packages/ModulusKit.Testing) | Test harness, in-memory test transport, and outbox/inbox assertion helpers |

::: tip Abstractions packages
The `Abstractions` packages contain only interfaces and contracts with zero third-party dependencies. Reference them in your Domain and Application layers to keep those layers clean. The implementation packages (`ModulusKit.Mediator` and `ModulusKit.Messaging`) are referenced only in Infrastructure and host projects.
:::

## What's Next

Now that Modulus is installed, walk through the end-to-end tutorial to create your first modular monolith solution.

[Your First Solution](/getting-started/first-solution)
