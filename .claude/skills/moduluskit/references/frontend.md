# The React frontend

- [After an endpoint changes](#after-an-endpoint-changes)
- [Layout of a module](#layout-of-a-module)
- [Rules the build checks](#rules-the-build-checks)
- [Add a page](#add-a-page)
- [Run it](#run-it)
- [Contracts without a frontend](#contracts-without-a-frontend)

A solution has a frontend if it has `web/kubb.config.ts`. It uses Vite, TanStack Router, TanStack Query and a client that Kubb generates from `openapi/`. It needs Node.js 22.22 or later in the 22 line, 24, or 26 and later.

To add one to an existing solution, run `modulus add-web`. The solution must come from ModulusKit 4.1 or later. Read the summary it prints, which lists any file it could not edit and the lines to add by hand.

## After an endpoint changes

Run these from the solution root, in this order:

```powershell
dotnet build
cd web
npm run codegen
npm run verify
```

`dotnet build` writes `openapi/Shop.WebApi_orders.json`. `codegen` turns it into `web/src/modules/orders/api/`. `verify` checks that the client matches the contract, then runs the type check, dependency rules, tests and production build.

Commit the contract, the generated client and `src/routeTree.gen.ts` with your code. Never edit files under a module's `api/` folder, because the next `codegen` replaces them.

## Layout of a module

```text
web/src/modules/orders/
  api/                      generated
  domain/                   pure functions and types, with their tests
  queries/                  orders.queries.ts wraps the generated query options
  commands/place-order/     PlaceOrderForm.tsx, usePlaceOrder.ts
  screens/                  OrderList.tsx
  ui/                       OrderTable.tsx
  index.ts                  what the rest of the app may import
```

## Rules the build checks

`npm run arch` enforces these, and `npm run verify` includes it:

- A module never imports another module. Combine them in a route.
- Modules do not import routes or app startup code.
- Code outside a module imports only its `index.ts`, as `@/modules/orders`.
- Only `queries/` and `commands/` call the generated client. Screens and UI go through them.
- `domain/` imports only itself and generated types.

## Add a page

1. Finish the endpoint. Give it a `WithName` and declare its responses, because hook names and response types come from them.
2. Run `dotnet build`, then `npm run codegen`.
3. Add the query or mutation under `queries/` or `commands/`, then the screen.
4. Export the screen from `index.ts`, add a route file under `web/src/routes/orders/` and link to it from `web/src/routes/__root.tsx`.
5. Run `npm run verify`.

`modulus add-module` creates a starter page for a new module. It skips the page, and says why, for names that clash with host routes (`api`, `healthz`, `readyz`) or that have a lowercase letter right after a digit (`Web3api`).

## Run it

Start the API with `dotnet run --project src/Shop.WebApi` and the frontend with `npm run dev` in `web/`. Vite forwards `/api/` to `http://localhost:5000`. Change that in `web/vite.config.ts` if the API listens elsewhere. With `--aspire`, `dotnet run --project aspire/Shop.AppHost` starts both.

In production the host serves the built files from `wwwroot`. The generated Dockerfile puts them there. A plain `dotnet publish` does not. The page itself is public, so protect data at the API.

## Contracts without a frontend

Solutions scaffolded by 4.1 or later have `openapi/` even without a frontend. The build starts the host to write it.

- To skip this for one build, use `dotnet build -p:OpenApiGenerateDocuments=false`. Do a normal build before you commit.
- Two DTOs with the same name in one module fail the build. Rename one.
- In Development, `/scalar` shows the API with a page for each module.
