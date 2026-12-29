# Outbox & Inbox migrations

`ModulusKit.Messaging` ships **provider-agnostic** — it does not pin SQL Server, PostgreSQL, or any other EF Core provider. You generate migrations once in your own host project against the provider you actually use.

## One-time setup

1. Pick a provider in your host project and install the matching EF Core packages:

   ```powershell
   # SQL Server
   dotnet add package Microsoft.EntityFrameworkCore.SqlServer
   dotnet add package Microsoft.EntityFrameworkCore.Design

   # PostgreSQL
   dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL
   dotnet add package Microsoft.EntityFrameworkCore.Design

   # SQLite
   dotnet add package Microsoft.EntityFrameworkCore.Sqlite
   dotnet add package Microsoft.EntityFrameworkCore.Design
   ```

2. Wire the contexts in `Program.cs`. Point `MigrationsAssembly` at the host project in both the registrations and design-time factories. Otherwise EF Core looks for migrations in `Modulus.Messaging`.

   ```csharp
   builder.Services.AddModulusMessaging(o =>
   {
       o.Transport = Transport.RabbitMq;
       o.ConnectionString = builder.Configuration.GetConnectionString("Rabbit");
       o.Assemblies.Add(typeof(Program).Assembly);
   });

   builder.Services.AddModulusOutbox(o =>
       o.UseSqlServer(builder.Configuration.GetConnectionString("Messaging"),
           b => b.MigrationsAssembly(typeof(Program).Assembly.GetName().Name)));
   builder.Services.AddModulusInbox(o =>
       o.UseSqlServer(builder.Configuration.GetConnectionString("Messaging"),
           b => b.MigrationsAssembly(typeof(Program).Assembly.GetName().Name)));
   ```

3. Add an `IDesignTimeDbContextFactory<T>` for each context so `dotnet ef` can construct them:

   ```csharp
   // OutboxContextFactory.cs in your host
   internal sealed class OutboxContextFactory : IDesignTimeDbContextFactory<OutboxDbContext>
   {
       public OutboxDbContext CreateDbContext(string[] args)
       {
           var options = new DbContextOptionsBuilder<OutboxDbContext>()
               .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=Messaging;",
                   b => b.MigrationsAssembly(typeof(Program).Assembly.GetName().Name))
               .Options;
           return new OutboxDbContext(options);
       }
   }
   ```

4. Generate the initial migrations:

   ```powershell
   dotnet ef migrations add InitialOutbox --context OutboxDbContext --output-dir Migrations/Outbox
   dotnet ef migrations add InitialInbox  --context InboxDbContext  --output-dir Migrations/Inbox
   ```

5. Apply migrations at startup. The helper skips unregistered contexts and contexts without migrations. If your application context owns the outbox table, apply its migrations separately.

   ```csharp
   var app = builder.Build();
   await app.UseModulusMessagingMigrationsAsync();
   app.Run();
   ```

   In scaffolded hosts with per-module OpenAPI documents, wrap `await app.UseModulusMessagingMigrationsAsync();` in `if (!ModuleOpenApiExtensions.IsGeneratingDocuments)` so builds cannot migrate the database.

## Schema reference

Both contexts are defined in this package and target the same database (or two separate ones — your choice). The relevant tables are:

| Table                     | Source                                  |
| ------------------------- | --------------------------------------- |
| `OutboxMessages`          | `OutboxDbContext` → `OutboxMessage`     |
| `InboxMessages`           | `InboxDbContext` → `InboxMessage`       |
| `InboxMessageConsumers`   | `InboxDbContext` → composite (Id, Name) |

Since 3.1.0 `OutboxMessages` also carries three new nullable columns — `TraceParent` (max 55) and `TraceState` (max 512) linking outbox dispatch spans back to the saving request, and `ScheduledOnUtc` gating scheduled publishes — and the polling index became `{ProcessedAt, NextAttemptOnUtc, ScheduledOnUtc, CreatedAt}`.

Since 4.0.0 `OutboxMessages` additionally carries two new nullable columns — `ClaimedBy` (max 100, the owning dispatcher instance's id) and `ClaimedUntil` (the claim's UTC lease expiry) — backing the multi-instance optimistic claim (`IOutboxStore.ClaimPending`) that replaced the plain `GetPending` fetch, so scaled-out dispatcher replicas no longer publish the same row twice. The polling index becomes `{ProcessedAt, NextAttemptOnUtc, ScheduledOnUtc, ClaimedUntil, CreatedAt}`. Upgrading from 3.x needs a follow-up migration (below); rows with `NULL` values in the new columns are simply unclaimed and behave exactly as before.

Also since 4.0.0, `InboxMessages` **loses** the `ProcessedOnUtc` column and the `{ProcessedOnUtc, OccurredOnUtc}` index that backed the removed dead API surface (`IInboxStore.GetPending`/`MarkAsProcessed`) — the reservation model in `InboxMessageConsumers` is the real processing record, and retention purges by `OccurredOnUtc`. The standalone `OccurredOnUtc` retention index stays. The same follow-up migration that adds the outbox claim columns will emit the column/index drop for the inbox context (run it for **both** contexts, as below).

The current polling/retention indexes (`{ProcessedAt, NextAttemptOnUtc, ScheduledOnUtc, ClaimedUntil, CreatedAt}` on Outbox; `OccurredOnUtc` on Inbox) are configured in `OnModelCreating` and will be created automatically when you generate the migrations.

## Re-generating after schema changes

Future schema changes (added columns, indexes, etc.) ship as updates to the entity classes in this package. After updating to a newer `ModulusKit.Messaging` version, generate a follow-up migration in your host project:

```powershell
dotnet ef migrations add MessagingV4 --context OutboxDbContext --output-dir Migrations/Outbox
dotnet ef migrations add MessagingV4 --context InboxDbContext  --output-dir Migrations/Inbox
```

(The 4.0 upgrade touches both contexts — outbox claim columns added, inbox `ProcessedOnUtc` dropped — so generate for both.) `UseModulusMessagingMigrationsAsync` will pick them up at the next startup.
