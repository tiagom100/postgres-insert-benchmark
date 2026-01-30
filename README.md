# PostgreSQL Insert Benchmark

Benchmarks comparing three PostgreSQL insertion strategies for the `movement` and `movement_mutable` tables with 1:1 relationship and shared primary key.

## 📋 Overview

This benchmark compares:

| Strategy | Variant | Description |
|----------|---------|-------------|
| **A) EF Core** | Default | Entity Framework Core with default settings |
| **A) EF Core** | Optimized | EF Core with AutoDetectChanges disabled, NoTracking, and ChangeTracker.Clear() |
| **B) CTE** | MultiRowValues | CTE with multirow `VALUES` clause and `RETURNING` |
| **B) CTE** | Unnest | CTE with `unnest()` function for typed arrays |
| **C) PreAllocated** | NextValLoop | Pre-fetch IDs via `nextval()` in loop, then bulk insert |
| **C) PreAllocated** | RangeReservation | Reserve ID range via `setval()`, then bulk insert |

## 🏗️ Table Schema

The benchmark uses the following existing tables (DO NOT recreate):

```sql
CREATE TABLE IF NOT EXISTS public.movement (
    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    acquirer_id BIGINT NOT NULL,
    provider_key VARCHAR(32) NOT NULL,
    merchant_subset_id BIGINT NOT NULL,
    movement_category_id SMALLINT NOT NULL,
    source_key VARCHAR(32) NULL,
    external_key VARCHAR(32) NOT NULL,
    financial_scheme_id SMALLINT NOT NULL,
    amount NUMERIC(24, 8) NOT NULL,
    accrual_date TIMESTAMPTZ NOT NULL,
    original_due_date DATE,
    due_date DATE NOT NULL,
    schedule_item_number SMALLINT,
    currency SMALLINT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS public.movement_mutable (
    id BIGINT PRIMARY KEY,
    merchant_subset_id BIGINT NOT NULL,
    due_date DATE NOT NULL,
    balance_key UUID NULL
);
```

## 🚀 Quick Start

### Prerequisites

- .NET 10 SDK
- PostgreSQL with the tables created
- Connection string configured

### Build

```bash
cd benchmarks/PostgresInsertBenchmark
dotnet build
```

### Run Examples

```bash
# Run all strategies with 100k rows and batch size 1000
dotnet run -- --rows 100000 --batch 1000

# Run with 1M rows and batch size 10000
dotnet run -- --rows 1000000 --batch 10000

# Run only CTE strategy
dotnet run -- --rows 100000 --batch 1000 --strategies Cte

# Run with custom connection string
dotnet run -- --connection "Host=myserver;Database=ledger;Username=user;Password=pass" --rows 100000

# Test unique index collision impact (1% duplicates)
dotnet run -- --rows 100000 --collision 0.01

# Quick test without warmup
dotnet run -- --rows 10000 --batch 500 --skip-warmup --iterations 1
```

## ⚙️ Configuration Options

| Option | Short | Default | Description |
|--------|-------|---------|-------------|
| `--connection` | `-c` | appsettings.json | PostgreSQL connection string |
| `--rows` | `-r` | 100000 | Total rows to insert per strategy |
| `--batch` | `-b` | 1000 | Rows per batch |
| `--iterations` | `-i` | 3 | Number of iterations |
| `--warmup` | `-w` | 1 | Warmup iterations |
| `--strategies` | `-s` | All | Strategies: All, EfCore, Cte, PreAllocated |
| `--collision` | | 0.0 | Collision rate for unique index (0.0-1.0) |
| `--cleanup-before` | | true | Cleanup before each run |
| `--cleanup-after` | | true | Cleanup after each run |
| `--seed` | | 42 | Random seed for reproducibility |
| `--skip-warmup` | | false | Skip warmup phase |

### EF Core Optimization Flags

| Option | Default | Description |
|--------|---------|-------------|
| `--ef-no-autodetect` | true | Disable AutoDetectChanges |
| `--ef-no-tracking` | true | Use NoTracking query behavior |
| `--ef-clear-tracker` | true | Clear ChangeTracker per batch |

## 📊 Metrics Collected

- **Wall Clock Time**: Total execution time
- **Batch Time**: Time per batch (avg, P95, stddev)
- **Throughput**: Rows per second
- **GC Collections**: Gen0, Gen1, Gen2 collection counts
- **Memory**: Total allocated bytes, peak working set
- **CPU Time**: Total processor time used

## 📈 Expected Results Interpretation

### Strategy Comparison

| Strategy | Expected Performance | Trade-offs |
|----------|---------------------|------------|
| **EF Core Default** | Slowest | Full change tracking overhead, easy to use |
| **EF Core Optimized** | 2-5x faster than default | Reduced tracking, still has ORM overhead |
| **CTE MultiRowValues** | Fast | Single SQL statement, but large query strings |
| **CTE Unnest** | Faster | Smaller SQL, PostgreSQL parses once |
| **PreAlloc NextValLoop** | Very Fast | Safe, but N sequence calls |
| **PreAlloc RangeReservation** | Fastest | ⚠️ Not safe for concurrent writers |

### Typical Results (100k rows, batch 1000)

| Strategy | Rows/s | Notes |
|----------|--------|-------|
| EF Core Default | 5,000-15,000 | Depends on network latency |
| EF Core Optimized | 15,000-40,000 | Significant improvement |
| CTE MultiRowValues | 30,000-80,000 | Query string size grows |
| CTE Unnest | 40,000-100,000 | More efficient parsing |
| PreAlloc NextValLoop | 50,000-120,000 | Overhead of fetching IDs |
| PreAlloc RangeReservation | 60,000-150,000 | Fastest but risky |

### Factors Affecting Results

1. **Network Latency**: Local Postgres will be faster than remote
2. **Batch Size**: Larger batches = fewer round trips, but more memory
3. **Index Overhead**: Unique index on `external_key` adds insert cost
4. **WAL/Checkpoints**: Postgres WAL writes can cause spikes
5. **Connection Pooling**: Not used in this benchmark

## ⚠️ Strategy C Risks (Pre-allocated IDs)

### NextValLoop Variant
- **Safe** for concurrent use
- Calls `nextval()` N times per batch
- Slightly slower than range reservation

### RangeReservation Variant
- **NOT SAFE** for concurrent writers!
- Reads `last_value` and calls `setval()` - not atomic
- Another process could call `nextval()` between read and setval
- Use only in single-writer scenarios or with external locking

### OVERRIDING SYSTEM VALUE
- Required because `movement.id` is `GENERATED ALWAYS AS IDENTITY`
- Allows manual ID insertion
- Sequence remains valid for future inserts

## 🧹 Data Cleanup

The benchmark uses a `run_id` prefix in `external_key` for easy cleanup:

```sql
-- Pattern: AOK-{runId}-{index}
DELETE FROM public.movement_mutable 
WHERE id IN (SELECT id FROM public.movement WHERE external_key LIKE 'AOK-%');

DELETE FROM public.movement WHERE external_key LIKE 'AOK-%';
```

### Cleanup Options

- `--cleanup-before true`: Clean before each iteration (default)
- `--cleanup-after true`: Clean after each iteration (default)
- Setting both to `false` will leave data in the database

### Transaction Rollback Alternative

The benchmark could use transaction rollback to avoid data persistence, but this:
- Distorts WAL behavior measurement
- May affect lock contention patterns
- Is not representative of production use

## 📁 Project Structure

```
benchmarks/PostgresInsertBenchmark/
├── Configuration/
│   └── BenchmarkOptions.cs       # Configuration model
├── Data/
│   └── BenchmarkDbContext.cs     # EF Core DbContext
├── DataGeneration/
│   └── MovementDataGenerator.cs  # Synthetic data generator
├── Entities/
│   ├── Movement.cs               # Movement entity
│   └── MovementMutable.cs        # MovementMutable entity
├── Reporting/
│   └── BenchmarkReporter.cs      # Console output formatting
├── Runner/
│   └── BenchmarkRunner.cs        # Main orchestrator
├── Strategies/
│   ├── IInsertStrategy.cs        # Strategy interface
│   ├── EfCoreStrategy.cs         # Strategy A: EF Core
│   ├── CteStrategy.cs            # Strategy B: CTE/Dapper
│   └── PreAllocatedIdStrategy.cs # Strategy C: Pre-allocated IDs
├── appsettings.json              # Default configuration
├── Program.cs                    # Entry point
└── PostgresInsertBenchmark.csproj
```

## 🔧 Development

### Adding New Strategies

1. Implement `IInsertStrategy` interface
2. Add to `BenchmarkRunner.BuildStrategies()`
3. Update `--strategies` option if needed

### Running in CI/CD

```bash
dotnet run -- \
  --connection "$POSTGRES_CONNECTION_STRING" \
  --rows 10000 \
  --batch 500 \
  --iterations 3 \
  --cleanup-after true
```

## 📝 License

Part of intl-ledger-engine project.
