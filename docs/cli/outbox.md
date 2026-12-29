# modulus outbox

Inspects and operates the **transactional outbox** database — the publisher-side messages that failed dispatch and stopped being retried. This is the counterpart to [`modulus dlq`](./dlq), which operates on broker dead-letter queues (the consumer side).

## Usage

Run `modulus outbox list-failed --schema orders` to target `orders.OutboxMessages`.
Without `--schema`, the command uses the default tables. SQLite has no schemas and rejects this option.

```bash
# Show messages that exhausted their dispatch retries
modulus outbox list-failed

# Reset a message so the outbox processor retries it on the next poll
modulus outbox retry 8f3c2a1e-...

# Permanently delete a message
modulus outbox purge 8f3c2a1e-...

# Report how many delivered messages a 7-day retention purge would remove...
modulus outbox purge-processed --older-than-days 7

# ...then actually delete them
modulus outbox purge-processed --older-than-days 7 --confirm
```

## Subcommands

| Subcommand | Description |
|---|---|
| `list-failed [--max-attempts N]` | List messages whose attempt count is at or above the threshold (default 5 — match your `MessagingOptions.RetryPolicy.MaxAttempts`). Shows id, attempts, creation time, event type, and last error. |
| `retry <messageId>` | Reset the attempt counter and clear the last error. The `OutboxProcessor` picks the message up on its next poll. |
| `purge <messageId>` | Permanently delete the message. |
| `purge-processed [--older-than-days N] [--batch-size N] [--confirm]` | Bulk-delete successfully published messages whose `ProcessedAt` is older than N days (default 7), in batches (default 500) until drained. **Without `--confirm` it only reports the matching row count.** Unprocessed and dead-lettered rows are never touched. For automatic cleanup, enable `MessagingOptions.Retention` instead — see [Outbox Pattern § Retention](/messaging/outbox-pattern#retention-cleanup). |

## Common Options

| Option | Description |
|---|---|
| `--connection-string <VALUE>` | Database connection string. Default: `ConnectionStrings:Default` from `--config`. |
| `--config <PATH>` | Path to appsettings.json (default: `./appsettings.json` in the current directory). |
| `--schema <name>` | SQL Server schema for all four outbox subcommands. |
| `--provider <SqlServer\|Sqlite>` | EF Core provider for the outbox database (default: SqlServer). |

The outbox is an EF Core database — the same one every scaffolded module's `DbContext` uses — not the message broker. Connection resolution order:

1. `--connection-string`, if passed.
2. `ConnectionStrings:Default` in the `--config` file (default `./appsettings.json`).
3. `Messaging:ConnectionString` in the same file, as a **legacy fallback only**, with a warning. That key is the *broker* connection string (`amqp://...`, a Service Bus namespace, ...); it happens to work here only because older scaffolds had nothing else to fall back to. Add `ConnectionStrings:Default` (or pass `--connection-string`) instead of relying on it.

If none of these resolve, or the resolved connection string can't actually reach a database, the command reports a friendly error and exits `1` — it never lets an unhandled exception escape.

## Exit Codes

| Code | Meaning |
|---|---|
| `0` | Success (including an empty `list-failed`). |
| `1` | Connection could not be resolved, or the message id was not found. |

## See Also

- [Outbox Pattern](/messaging/outbox-pattern) — how messages get here
- [`modulus dlq`](./dlq) — the broker-side counterpart
