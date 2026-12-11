# FAQ: SQLite database is locked in EF Core

Direct answers for the questions people paste into search and chat tools. The package is [EntityFrameworkCore.Sqlite.Concurrency](https://www.nuget.org/packages/EntityFrameworkCore.Sqlite.Concurrency).

## How do I fix SQLite database is locked in EF Core?

Replace `options.UseSqlite(...)` with `options.UseSqliteWithConcurrency(...)`. That queues in-process writes, turns on WAL, sets a busy timeout, and upgrades deferred `BEGIN` to `BEGIN IMMEDIATE`. The exception text is `SQLite Error 5: 'database is locked'` (`SQLITE_BUSY`).

```csharp
options.UseSqliteWithConcurrency("Data Source=app.db");
```

Do not put the file on NFS or SMB. WAL needs every connection on the same machine.

## What is SQLITE_BUSY_SNAPSHOT?

`SQLITE_BUSY_SNAPSHOT` is SQLite extended error 517 (`5 | (2 << 8)`). The message is still `SQLite Error 5: 'database is locked'`. It means a WAL read snapshot went stale because another writer committed before this transaction tried to write. Retrying the same statement fails again. Roll back and run the whole operation again. This package does that in `ExecuteWithRetryAsync` and `ExecuteWriteAsync`, and it starts write transactions with `BEGIN IMMEDIATE` so the snapshot is less likely to go stale.

## Does EF Core SQLite support concurrent writes?

EF Core does not make SQLite a multi-writer database. SQLite allows one writer at a time. `Microsoft.Data.Sqlite` will throw `SQLITE_BUSY` when a second writer cannot get the lock. This package serializes writers inside one process with a channel queue so they wait in order instead of failing. Separate processes still rely on SQLite's busy timeout.

## Should I use WAL mode with EF Core?

Yes, for a database file on a local disk. WAL lets readers run while one writer is active. This package sets `PRAGMA journal_mode=WAL` on first open. Do not use `Cache=Shared` with WAL. The package throws `ArgumentException` if the connection string contains it. Pooling (`Pooling=true`) is the reuse option that stays compatible with WAL.

## How do I do fast bulk inserts with SQLite in EF Core?

Call `BulkInsertOptimizedAsync`. It writes in chunks of 1,000, clears the change tracker between chunks, and holds the write queue for the whole import.

```csharp
await context.BulkInsertOptimizedAsync(records);
```

On a 4 vCPU Linux VM (BenchmarkDotNet ShortRun, 3 iterations), that was about 4.5x faster than calling `SaveChangesAsync` once per entity for 1,000 rows (54 ms vs 240 ms on .NET 10) and about 100x faster for 10,000 rows (118 ms vs 12.2 s). The comparison is against per-entity saves, not against a hand-batched import.

## Which .NET and EF Core versions are supported?

| Your project | Supported use |
|---|---|
| net11.0 | EF Core 11.0.0 and Microsoft.Data.Sqlite 11.0.0 |
| net10.0 | EF Core 10.0.15 and Microsoft.Data.Sqlite 10.0.15 |
| net8.0, net9.0, or netstandard2.0 | Connection helpers only (`SqliteConnectionEnhancer`, `SqliteConcurrencyOptions`). `UseSqliteWithConcurrency` is not in that build |
| .NET Framework, UWP, classic Xamarin | Not supported |

SQLite 3.35.0 or newer. `SQLITE_BUSY_SNAPSHOT` needs SQLite 3.37.0 or newer, which current `Microsoft.Data.Sqlite` packages ship.

## Related pages

- [Troubleshooting SQLITE_BUSY](troubleshooting-sqlite-busy.md)
- [Concurrent EF Core patterns](concurrent-efcore-patterns.md)
- [Performance guide](performance-guide.md)
- [Migration guide](migration-guide.md)
