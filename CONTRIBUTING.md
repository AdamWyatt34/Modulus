# Contributing to Modulus

## Building

```powershell
dotnet build Modulus.slnx
dotnet test Modulus.slnx --filter "Category!=E2E"
```

The E2E tests require npm and Node.js 22.22 or later in the 22 line, 24, or 26 and later. Run the feed script and tests in the same PowerShell session.

To run the end-to-end CLI integration tests (slow — they scaffold solutions, run `dotnet build`, and the run-grade test additionally boots the scaffolded WebApi, asserts its HTTP endpoints, runs `doctor --strict`, and executes the scaffolded test suite):

```powershell
# Pack HEAD into a local feed first, otherwise the scaffold pins the CLI's unpublished
# MinVer version and restore fails at an untagged HEAD. The script sets
# MODULUS_E2E_FEED and MODULUS_E2E_PACKAGE_VERSION for the current session.
pwsh -NoExit scripts/New-E2EFeed.ps1
dotnet test Modulus.slnx --filter "Category=E2E"
```

With those environment variables unset, the E2E tests scaffold against nuget.org using the CLI's own version — the post-publish smoke path. The E2E job runs in CI on both Ubuntu and Windows against a HEAD-packed feed.

## Releasing a package

Each of the ten `ModulusKit.*` packages is versioned independently by [MinVer](https://github.com/adamralph/minver) using a per-package git-tag prefix. Untagged builds are pre-release (`0.0.0-alpha.0.<height>`).

| Tag prefix             | Package                                  |
| ---------------------- | ---------------------------------------- |
| `cli-v`                | `ModulusKit.Cli`                         |
| `mediator-v`           | `ModulusKit.Mediator`                    |
| `mediator-abs-v`       | `ModulusKit.Mediator.Abstractions`       |
| `messaging-v`          | `ModulusKit.Messaging`                   |
| `messaging-abs-v`      | `ModulusKit.Messaging.Abstractions`      |
| `messaging-rabbitmq-v` | `ModulusKit.Messaging.RabbitMq`          |
| `messaging-asb-v`      | `ModulusKit.Messaging.AzureServiceBus`   |
| `generators-v`         | `ModulusKit.Generators`                  |
| `analyzers-v`          | `ModulusKit.Analyzers`                   |
| `testing-v`            | `ModulusKit.Testing`                     |

You can release a library on its own only if each ModulusKit package it depends on has a release tag on the same commit.

To ship a new version of, for example, the CLI:

```powershell
git tag cli-v2.1.0
git push --tags
```

The `publish` job in `.github/workflows/ci.yml` runs only for tag pushes, picks up the prefix, and pushes **only the matching package** to NuGet. Other packages keep their previously released version.

### Coordinated releases

The scaffolded `Directory.Packages.props` pins **all ten** `ModulusKit.*` packages to a single version computed from the CLI's own assembly, and `modulus doctor` warns on version skew — so prefer coordinated releases where every package is tagged at the same version:

```powershell
# Push each tag individually — a batched push of more than three tags emits no push
# events, so GitHub starts no publish runs (see the release checklist below).
foreach ($prefix in 'mediator-abs-v','messaging-abs-v','mediator-v','messaging-v','messaging-rabbitmq-v','messaging-asb-v','testing-v','generators-v','analyzers-v','cli-v') {
  git tag "${prefix}2.0.0"
  git push origin "${prefix}2.0.0"
}
```

Tag dependencies first because packing a stable package while a dependency is still a prerelease fails the run with NU5104.

If you publish a library at a different version than the CLI, users can pin a known-good library set with `modulus init Sample --modulus-kit-version 1.2.4`, and move existing solutions with `modulus upgrade --version <x>`.

### Release checklist

1. `CHANGELOG.md`: write the release section. During development, accumulate notes under an `[Unreleased]` heading; at release time retitle it to `[<version>] - <date>` (or add the versioned, dated section directly if no `[Unreleased]` section was kept — releases in this repo are cut directly, so there is no permanent `[Unreleased]` section between releases). Add the matching `[<version>]: ...compare...` link reference at the bottom of the file. Set the version label in `docs/.vitepress/config.mts`, and search `README.md`, the package READMEs and `docs/` for anything the release makes out of date. Package READMEs cannot change after publishing.
2. Push `main` and wait for a fully green CI run (the E2E job proves scaffolds build against HEAD-packed packages).
3. Tag all ten prefixes at the release version from that green SHA and push the tags (each tag triggers a `publish` run for its package; `--skip-duplicate` makes partial re-runs safe). **Always tag the explicit SHA** (`git tag "${prefix}<x>" <green-sha>`), never bare `git tag` against whatever HEAD happens to be — the publish workflow checks out the tag's commit and MinVer stamps the tag's version onto *that* tree, so a tag on a stale checkout ships old code under a new version number. **Push the tags one `git push` at a time** — GitHub emits no push events (and therefore starts no workflow runs) when a single push contains more than three tags, so a batched `git push origin tag1 … tag10` uploads the tags but silently publishes nothing. If that happens, delete the remote tags and re-push them individually.
4. Verify all ten publish runs succeeded and the packages are indexed on nuget.org (indexing can lag ~15 minutes).
5. Smoke on a clean machine/directory (no `MODULUS_E2E_*` env vars): `dotnet tool install -g ModulusKit.Cli --version <x>`, `modulus init Smoke`, `dotnet build`, `modulus doctor`.
6. Post-release hygiene bumps (one follow-up PR): set `PackageValidationBaselineVersion` in `Directory.Build.targets` to the version just released, so the next cycle's pack validates against it; promote each project's `PublicAPI.Unshipped.txt` entries into `PublicAPI.Shipped.txt` (leaving Unshipped with only the `#nullable enable` header); and if this was a brand-new package's first release, delete its `NoPackageBaseline` property so it joins baseline validation. When the baseline reaches 5.0.0, delete `CompatibilitySuppressions.xml` and its `ApiCompatSuppressionFile` item in `Directory.Build.targets`. Pack fails on an unused suppression.

### NuGet publishing credentials

The `publish` job prefers **trusted publishing** (OIDC): configure a trusted-publishing policy for this repository/workflow on nuget.org and set the `NUGET_USER` repository *variable* to the nuget.org profile name — the `NuGet/login` action then mints a short-lived API key per run and no long-lived secret exists to leak. Until that policy exists (or if the variable is unset), the job falls back to the legacy `NUGET_API_KEY` repository secret. Once trusted publishing is verified working, delete the secret.

## Adding an analyzer rule

See the existing `Modulus.Analyzers` project — each rule follows the `MOD00x` numbering and ships with both a diagnostic descriptor (in `DiagnosticDescriptors.cs`) and a Roslyn analyzer class. Add tests under `tests/Modulus.Analyzers.Tests` using `Microsoft.CodeAnalysis.CSharp.Analyzer.Testing`.

## Adding a template

Templates live under `src/Modulus.Templates/templates/` and are embedded into the assembly. Add the new file under `init/`, `module/` or `module-web/` (frontend files for each module), then register it in `ResourceManifest.cs`. Test the scaffolding via `tests/Modulus.Cli.Tests/Handlers/InitHandlerTests.cs` or `AddModuleHandlerTests.cs`.

To refresh the frontend, scaffold it from this checkout with `dotnet run --project src/Modulus.Cli -- init Shop --web --no-restore --output <folder outside the repo>`. An installed `modulus` would copy its own older templates back. Change `web/package.json`, then run `npm install`, `npm run codegen` and `npm run verify` in `web/` before adding modules. Copy the manifest, lockfile and `src/routeTree.gen.ts` back to their `.template` paths under `templates/init/web/`. Restore `{{SolutionNameLower}}-web` in the manifest and both lockfile name fields. Keep the files at LF. Then run the E2E tests: without modules, `npm run codegen` does not run Kubb.

Read the supported Node range from `packages[""].engines.node` in the lockfile. Check the dependency entries' `engines.node` ranges before changing it and keep the manifest and documentation in sync. The Node version that scaffolds use is in `WebWiring.cs` (workflow and Dockerfile), `docs/cli/init.md` and `docs/frontend/index.md`. Raise it together with `node-version` in `.github/workflows/ci.yml`.
