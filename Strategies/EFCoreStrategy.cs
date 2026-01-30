using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PostgresInsertBenchmark.Data;
using PostgresInsertBenchmark.DataGeneration;
using PostgresInsertBenchmark.Entities;

namespace PostgresInsertBenchmark.Strategies;

/// <summary>
/// Strategy A: EF Core "pure" insertion with 1:1 PK shared mapping.
/// Supports configurable optimizations for change tracking.
/// </summary>
public class EfCoreStrategy(
    Func<BenchmarkDbContext> contextFactory,
    EfCoreOptimizations optimizations) : IInsertStrategy
{
    public string Name => "EF Core";
    public string Variant => optimizations.ToString();

    public async Task<StrategyResult> ExecuteAsync(
        string runId,
        int totalRows,
        int batchSize,
        double collisionRate,
        CancellationToken cancellationToken)
    {
        var generator = new MovementDataGenerator(runId, collisionRate);
        var batchResults = new List<BatchResult>();
        var process = Process.GetCurrentProcess();
        
        // Capture initial GC stats
        var initialGen0 = GC.CollectionCount(0);
        var initialGen1 = GC.CollectionCount(1);
        var initialGen2 = GC.CollectionCount(2);
        var initialAllocated = GC.GetTotalAllocatedBytes(precise: false);
        var initialCpuTime = process.TotalProcessorTime;
        long peakWorkingSet = 0;

        var totalStopwatch = Stopwatch.StartNew();
        var batchCount = (int)Math.Ceiling((double)totalRows / batchSize);

        for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            
            var currentBatchSize = Math.Min(batchSize, totalRows - (batchIndex * batchSize));
            var movements = generator.GenerateBatch(batchIndex, currentBatchSize);
            
            var memoryBefore = GC.GetTotalMemory(forceFullCollection: false);
            var batchStopwatch = Stopwatch.StartNew();

            await using var context = contextFactory();
            
            // Apply optimizations
            if (optimizations.DisableAutoDetectChanges)
            {
                context.ChangeTracker.AutoDetectChangesEnabled = false;
            }
            
            if (optimizations.UseNoTracking)
            {
                context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            }

            // Add movements (EF Core will handle the 1:1 relationship)
            foreach (var movement in movements)
            {
                // Set the mutable's reference to parent
                if (movement.Mutable != null)
                {
                    movement.Mutable.Movement = movement;
                }
                context.Movements.Add(movement);
            }

            await context.SaveChangesAsync(cancellationToken);
            
            // Clear tracker if optimization is enabled
            if (optimizations.ClearTrackerPerBatch)
            {
                context.ChangeTracker.Clear();
            }

            batchStopwatch.Stop();
            var memoryAfter = GC.GetTotalMemory(forceFullCollection: false);
            
            process.Refresh();
            peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);

            batchResults.Add(new BatchResult(
                batchIndex,
                currentBatchSize,
                batchStopwatch.Elapsed,
                memoryBefore,
                memoryAfter
            ));
        }

        totalStopwatch.Stop();
        process.Refresh();

        return new StrategyResult(
            Name,
            Variant,
            totalRows,
            batchSize,
            totalStopwatch.Elapsed,
            batchResults,
            GC.CollectionCount(0) - initialGen0,
            GC.CollectionCount(1) - initialGen1,
            GC.CollectionCount(2) - initialGen2,
            GC.GetTotalAllocatedBytes(precise: false) - initialAllocated,
            Math.Max(peakWorkingSet, process.WorkingSet64),
            process.TotalProcessorTime - initialCpuTime
        );
    }

    public async Task CleanupAsync(string runId, CancellationToken cancellationToken)
    {
        await using var context = contextFactory();
        // Use truncated runId to match the generator
        var truncatedRunId = runId.Length > 8 ? runId[..8] : runId;
        var prefix = $"B-{truncatedRunId}-%";
        
        // Delete mutable first (FK constraint)
        await context.Database.ExecuteSqlRawAsync(
            """
            DELETE FROM public.movement_mutable 
            WHERE id IN (SELECT id FROM public.movement WHERE external_key LIKE {0})
            """,
            [prefix],
            cancellationToken);
        
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.movement WHERE external_key LIKE {0}",
            [prefix],
            cancellationToken);
    }
}

/// <summary>
/// Configuration flags for EF Core optimizations.
/// </summary>
public record EfCoreOptimizations(
    bool DisableAutoDetectChanges = false,
    bool UseNoTracking = false,
    bool ClearTrackerPerBatch = false)
{
    public static EfCoreOptimizations None => new();
    public static EfCoreOptimizations AllEnabled => new(true, true, true);
    
    public override string ToString()
    {
        var flags = new List<string>();
        if (DisableAutoDetectChanges) flags.Add("NoAutoDetect");
        if (UseNoTracking) flags.Add("NoTracking");
        if (ClearTrackerPerBatch) flags.Add("ClearTracker");
        return flags.Count > 0 ? string.Join("+", flags) : "Default";
    }
}
