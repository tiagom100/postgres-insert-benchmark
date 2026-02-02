using Microsoft.EntityFrameworkCore;
using PostgresInsertBenchmark.Configuration;
using PostgresInsertBenchmark.Data;
using PostgresInsertBenchmark.Reporting;
using PostgresInsertBenchmark.Strategies;

namespace PostgresInsertBenchmark.Runner;

/// <summary>
/// Main benchmark runner that orchestrates strategy execution.
/// </summary>
public class BenchmarkRunner(BenchmarkOptions options)
{
    private readonly List<(string Name, string Variant, List<StrategyResult> Results)> _allResults = [];

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        BenchmarkReporter.PrintHeader(options);

        var strategies = BuildStrategies();

        foreach (var strategy in strategies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await RunStrategyAsync(strategy, cancellationToken);
            }
            catch (Exception ex)
            {
                BenchmarkReporter.PrintError($"Strategy {strategy.Name} ({strategy.Variant}) failed", ex);
            }
        }

        if (_allResults.Count > 0)
        {
            BenchmarkReporter.PrintAggregateResults(_allResults);
        }
    }

    private async Task RunStrategyAsync(IInsertStrategy strategy, CancellationToken cancellationToken)
    {
        BenchmarkReporter.PrintStrategyStart(strategy.Name, strategy.Variant);

        var results = new List<StrategyResult>();

        // Warmup
        if (!options.SkipWarmup && options.WarmupIterations > 0)
        {
            for (var i = 0; i < options.WarmupIterations; i++)
            {
                BenchmarkReporter.PrintWarmupStart();
                var warmupRunId = $"warmup-{Guid.NewGuid():N}";

                try
                {
                    if (options.CleanupBeforeRun)
                    {
                        await strategy.CleanupAsync(warmupRunId, cancellationToken);
                    }

                    // Run with smaller dataset for warmup
                    var warmupRows = Math.Min(options.TotalRows / 10, 1000);
                    await strategy.ExecuteAsync(
                        warmupRunId,
                        warmupRows,
                        Math.Min(options.BatchSize, warmupRows),
                        0.0, // No collisions for warmup
                        cancellationToken);

                    if (options.CleanupAfterRun)
                    {
                        await strategy.CleanupAsync(warmupRunId, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    BenchmarkReporter.PrintError($"Warmup failed for {strategy.Name}", ex);
                    // Try to cleanup even on failure
                    try { await strategy.CleanupAsync(warmupRunId, cancellationToken); }
                    catch { /* ignore cleanup errors */ }
                }
            }
        }

        // Actual iterations
        for (var iteration = 1; iteration <= options.Iterations; iteration++)
        {
            BenchmarkReporter.PrintIterationStart(iteration, options.Iterations);
            var runId = $"{strategy.Name}-{strategy.Variant}-{iteration}-{Guid.NewGuid():N}";

            try
            {
                if (options.CleanupBeforeRun)
                {
                    BenchmarkReporter.PrintCleanupStart(runId);
                    await strategy.CleanupAsync(runId, cancellationToken);
                    BenchmarkReporter.PrintCleanupComplete();
                }

                // Force GC before each iteration for clean measurement
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);

                var result = await strategy.ExecuteAsync(
                    runId,
                    options.TotalRows,
                    options.BatchSize,
                    options.CollisionRate,
                    cancellationToken);

                results.Add(result);
                BenchmarkReporter.PrintStrategyResult(result);

                if (options.CleanupAfterRun)
                {
                    BenchmarkReporter.PrintCleanupStart(runId);
                    await strategy.CleanupAsync(runId, cancellationToken);
                    BenchmarkReporter.PrintCleanupComplete();
                }
            }
            catch (Exception ex)
            {
                BenchmarkReporter.PrintError($"Iteration {iteration} failed for {strategy.Name}", ex);
                // Try to cleanup even on failure
                try { await strategy.CleanupAsync(runId, cancellationToken); }
                catch { /* ignore cleanup errors */ }
            }
        }

        if (results.Count > 0)
        {
            _allResults.Add((strategy.Name, strategy.Variant, results));
        }
    }

    private List<IInsertStrategy> BuildStrategies()
    {
        var strategies = new List<IInsertStrategy>();
        var selectedStrategies = options.Strategies.ToLowerInvariant();

        // EF Core Strategy
        if (selectedStrategies is "all" or "efcore")
        {
            // EF Core with default settings
            strategies.Add(new EfCoreStrategy(
                CreateDbContextFactory,
                EfCoreOptimizations.None));

            // EF Core with all optimizations
            strategies.Add(new EfCoreStrategy(
                CreateDbContextFactory,
                new EfCoreOptimizations(
                    options.EfDisableAutoDetect,
                    options.EfUseNoTracking,
                    options.EfClearTrackerPerBatch)));
        }

        // CTE Strategy
        if (selectedStrategies is "all" or "cte")
        {
            strategies.Add(new CteStrategy(options.ConnectionString, CteVariant.MultiRowValues));
            strategies.Add(new CteStrategy(options.ConnectionString, CteVariant.Unnest));
        }

        // Pre-allocated ID Strategy
        if (selectedStrategies is "all" or "preallocated")
        {
            // NextValLoop variants
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.NextValLoop_MultiRow));
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.NextValLoop_Unnest));
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.NextValLoop_BulkCopy));
            
            // RangeReservation variants
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.RangeReservation_MultiRow));
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.RangeReservation_Unnest));
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.RangeReservation_BulkCopy));

            // OPTIMIZED: CTE-based variants (fewer round-trips)
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.NextValLoop_CteUnnest));
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.RangeReservation_CteUnnest));
            
            // MOST OPTIMIZED: Single statement (1 round-trip total)
            strategies.Add(new PreAllocatedIdStrategy(options.ConnectionString, PreAllocVariant.SingleStatement_CteUnnest));
        }

        return strategies;
    }

    private BenchmarkDbContext CreateDbContextFactory()
    {
        var optionsBuilder = new DbContextOptionsBuilder<BenchmarkDbContext>();
        optionsBuilder.UseNpgsql(options.ConnectionString, npgsqlOptions =>
        {
            npgsqlOptions.CommandTimeout(300); // 5 minute timeout
        });

        return new BenchmarkDbContext(optionsBuilder.Options);
    }
}
