# modulus add-web

Add the [React frontend](/frontend/) to an existing Modulus solution. Use a solution created with ModulusKit 4.1.0 or later. The CLI checks for `src/BuildingBlocks.Infrastructure/OpenApi/ModuleOpenApiExtensions.cs` because the client generator needs per-module contracts.

```bash
modulus add-web [--solution <path>] [--dry-run] [--no-restore]
```

| Option | Effect |
| --- | --- |
| `--solution`, `-s` | Select a solution file or directory. By default the CLI searches the current directory and its parents. |
| `--dry-run` | List files to create, edit or leave alone, the reasons and the commands. Writes nothing and runs nothing. |
| `--no-restore` | Skip `dotnet restore`, `npm install` and `npm run codegen`. |

## What changes

Start with an absent or empty `web/` folder. The command creates the app, its lockfile and initial route tree there. It also creates `src/Shop.WebApi/wwwroot/.gitkeep` if the web root is absent. For a solution named `Shop`, it checks six files.

| File | Edit |
| --- | --- |
| `src/Shop.WebApi/Program.cs` | Serve static files, return 404 for unmatched API paths and serve the page for client routes. |
| `Directory.Packages.props` | Pin `Aspire.Hosting.JavaScript` to the AppHost version. |
| `aspire/Shop.AppHost/Shop.AppHost.csproj` | Reference that package. |
| `aspire/Shop.AppHost/Program.cs` | Start Vite with the WebApi address and include built assets in publish output. |
| `.github/workflows/ci.yml` | Check committed contracts and run frontend verification. |
| `Dockerfile` | Build the app in a Node stage and copy its output to `wwwroot`. |

The page and static files are public even when the host requires a login everywhere. `add-web` warns you if enabling static files would expose existing files in `wwwroot`, including in a dry run. Check API authorization separately. If you changed `.dockerignore`, make sure the build context includes `web/` and excludes `node_modules/`.

The CLI skips absent optional integrations and recognizes completed edits. If it finds existing static file handling, competing workflow steps or a missing or ambiguous insertion point, it leaves the file untouched and prints the reason and lines to add by hand. It treats the three Aspire edits as a unit. If one cannot be made, it leaves all three files alone. Check the notes for a custom `/` endpoint or a different local API port.

The CLI runs `dotnet restore` only after an Aspire edit. It runs `npm install` and `npm run codegen` in `web/`. It makes no commit and never runs `dotnet build`. Check the summary even on exit code 0. To finish, run `dotnet build` from the root, then `npm run codegen` and `npm run verify` in `web/`. Commit `openapi/`, `web/` and the edited files together.

## After a stopped run

If a write was interrupted, inspect `web/` and remove only what the interrupted run created there. Move or rename any frontend of your own. Rerun `modulus add-web` to finish the remaining edits. If npm failed or was skipped, run `npm install` and `npm run codegen` in `web/` instead of rerunning the command.

## Give an existing module a page

Generation creates clients from existing contracts. It creates no pages for existing modules. For an endpoint module that meets the [name rules](/frontend/#names-and-endpoints), copy these four files from a module created with `add-module` after the frontend was installed.

```text
web/src/modules/catalog/index.ts
web/src/modules/catalog/queries/catalog.queries.ts
web/src/modules/catalog/screens/CatalogHome.tsx
web/src/routes/catalog/index.tsx
```

Replace `Catalog`, `catalog`, the route and the sample query with the target module's names and generated hook. Use ASCII letters and digits with no lowercase letter after a digit. Avoid `api`, `healthz`, `readyz`, `bin`, `obj`, `v1` and the `System` and `Microsoft` prefixes. Run `npm run codegen`, add a link in `web/src/routes/__root.tsx` and run `npm run verify`.
