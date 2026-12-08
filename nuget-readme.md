# EntityFrameworkCore.Sqlite.Concurrency

Fix `SQLite Error 5: 'database is locked'` (`SQLITE_BUSY`) and `SQLITE_BUSY_SNAPSHOT` in Entity Framework Core. Replace `UseSqlite` with `UseSqliteWithConcurrency`. In-process concurrent writes are queued, WAL and busy timeout are set, and bulk inserts are batched.

About 4.5x faster than per-entity `SaveChanges` at 1,000 rows, and about 100x at 10,000 rows (BenchmarkDotNet ShortRun, Linux, 4 vCPU).

## Install

```bash
dotnet add package EntityFrameworkCore.Sqlite.Concurrency
```

## Usage

```csharp
options.UseSqliteWithConcurrency("Data Source=app.db");
```

ASP.NET Core:

```csharp
builder.Services.AddConcurrentSqliteDbContext<AppDbContext>("Data Source=app.db");
```

Background work (`Task.WhenAll`, hosted services): use a factory so each task has its own `DbContext`.

```csharp
builder.Services.AddConcurrentSqliteDbContextFactory<AppDbContext>("Data Source=app.db");
```

Bulk insert:

```csharp
await context.BulkInsertOptimizedAsync(records);
```

## When to use this

| Approach | What it does | Limit |
|---|---|---|
| `PRAGMA busy_timeout` only | SQLite retries the lock for a while | Under sustained concurrent writes the timeout still expires and you get `SQLITE_BUSY` |
| `Cache=Shared` | One shared page cache | Incompatible with WAL. This package rejects it at startup |
| Hand-written retry | Catches `SQLITE_BUSY` and tries again | `SQLITE_BUSY_SNAPSHOT` (517) needs the whole operation restarted, not the same statement |
| This package | In-process write queue, WAL, busy timeout, `BEGIN IMMEDIATE`, backoff, batched inserts | One machine. Do not put the database on NFS or SMB |

## Versions

| App target | What you get |
|---|---|
| net11.0 | EF Core 11 |
| net10.0 | EF Core 10.0.x |
| net8.0, net9.0, netstandard2.0 | Connection layer only. No `UseSqliteWithConcurrency` |

## Docs

- FAQ: https://github.com/CornerstoneCode/EntityFrameworkCore.Sqlite.Concurrency/blob/main/docs/faq.md
- Troubleshooting: https://github.com/CornerstoneCode/EntityFrameworkCore.Sqlite.Concurrency/blob/main/docs/troubleshooting-sqlite-busy.md
- Changelog: https://github.com/CornerstoneCode/EntityFrameworkCore.Sqlite.Concurrency/blob/main/CHANGELOG.md
- Full README: https://github.com/CornerstoneCode/EntityFrameworkCore.Sqlite.Concurrency/blob/main/README.md

MIT License. Copyright (c) 2026 Mike Gotfryd.
