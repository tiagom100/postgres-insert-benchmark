namespace PostgresInsertBenchmark.Strategies;

/// <summary>
/// Result of a single batch insertion.
/// </summary>
public record BatchResult(
    int BatchIndex,
    int RowCount,
    TimeSpan Duration,
    long MemoryBefore,
    long MemoryAfter
);

/// <summary>
/// Result of a complete strategy run.
/// </summary>
public record StrategyResult(
    string StrategyName,
    string Variant,
    int TotalRows,
    int BatchSize,
    TimeSpan TotalDuration,
    List<BatchResult> BatchResults,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    long TotalAllocatedBytes,
    long PeakWorkingSet,
    TimeSpan TotalCpuTime
)
{
    public double RowsPerSecond => TotalRows / TotalDuration.TotalSeconds;
    public double MovementsPerSecond => RowsPerSecond; // 1 movement = 1 movement_mutable
    public double AverageBatchMs => BatchResults.Average(b => b.Duration.TotalMilliseconds);
    public double P95BatchMs => CalculatePercentile(BatchResults.Select(b => b.Duration.TotalMilliseconds).ToList(), 95);
    public double StdDevBatchMs => CalculateStdDev(BatchResults.Select(b => b.Duration.TotalMilliseconds).ToList());

    private static double CalculatePercentile(List<double> values, int percentile)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var index = (int)Math.Ceiling(percentile / 100.0 * values.Count) - 1;
        return values[Math.Max(0, Math.Min(index, values.Count - 1))];
    }

    private static double CalculateStdDev(List<double> values)
    {
        if (values.Count <= 1) return 0;
        var avg = values.Average();
        var sumOfSquares = values.Sum(v => Math.Pow(v - avg, 2));
        return Math.Sqrt(sumOfSquares / (values.Count - 1));
    }
}

/// <summary>
/// Common interface for all insertion strategies.
/// </summary>
public interface IInsertStrategy
{
    string Name { get; }
    string Variant { get; }
    
    /// <summary>
    /// Executes the insertion strategy.
    /// </summary>
    Task<StrategyResult> ExecuteAsync(
        string runId,
        int totalRows,
        int batchSize,
        double collisionRate,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Cleans up data inserted during the run.
    /// </summary>
    Task CleanupAsync(string runId, CancellationToken cancellationToken);
}
