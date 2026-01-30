namespace PostgresInsertBenchmark.Configuration;

/// <summary>
/// Benchmark configuration options.
/// </summary>
public class BenchmarkOptions
{
    /// <summary>
    /// PostgreSQL connection string.
    /// </summary>
    public string ConnectionString { get; set; } = "Host=localhost;Database=ledger;Username=postgres;Password=postgres";

    /// <summary>
    /// Total number of rows to insert per strategy.
    /// </summary>
    public int TotalRows { get; set; } = 100_000;

    /// <summary>
    /// Number of rows per batch insert.
    /// </summary>
    public int BatchSize { get; set; } = 1_000;

    /// <summary>
    /// Number of iterations to run for each strategy (for statistical significance).
    /// </summary>
    public int Iterations { get; set; } = 3;

    /// <summary>
    /// Number of warmup iterations (not counted in results).
    /// </summary>
    public int WarmupIterations { get; set; } = 1;

    /// <summary>
    /// Rate of duplicate key generation for unique index testing (0.0 = 0%, 0.01 = 1%).
    /// Set to 0 to avoid unique constraint violations.
    /// </summary>
    public double CollisionRate { get; set; } = 0.0;

    /// <summary>
    /// Whether to cleanup data after each run.
    /// </summary>
    public bool CleanupAfterRun { get; set; } = true;

    /// <summary>
    /// Whether to cleanup data before each run (ensures clean state).
    /// </summary>
    public bool CleanupBeforeRun { get; set; } = true;

    /// <summary>
    /// EF Core: Disable AutoDetectChanges during insert loop.
    /// </summary>
    public bool EfDisableAutoDetect { get; set; } = true;

    /// <summary>
    /// EF Core: Use NoTracking query behavior.
    /// Note: This primarily affects queries, not inserts, but reduces memory overhead.
    /// </summary>
    public bool EfUseNoTracking { get; set; } = true;

    /// <summary>
    /// EF Core: Clear change tracker after each batch.
    /// </summary>
    public bool EfClearTrackerPerBatch { get; set; } = true;

    /// <summary>
    /// Whether to run all strategies or a specific subset.
    /// Valid values: All, EfCore, Cte, PreAllocated
    /// </summary>
    public string Strategies { get; set; } = "All";

    /// <summary>
    /// Random seed for reproducible data generation.
    /// </summary>
    public int Seed { get; set; } = 42;

    /// <summary>
    /// Whether to skip the warmup phase.
    /// </summary>
    public bool SkipWarmup { get; set; } = false;

    /// <summary>
    /// Whether to ensure tables exist before running (creates if missing).
    /// </summary>
    public bool EnsureTables { get; set; } = true;
}
