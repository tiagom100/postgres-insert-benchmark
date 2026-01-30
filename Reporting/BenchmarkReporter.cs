using Spectre.Console;
using PostgresInsertBenchmark.Strategies;

namespace PostgresInsertBenchmark.Reporting;

/// <summary>
/// Generates console reports for benchmark results using Spectre.Console.
/// </summary>
public static class BenchmarkReporter
{
    public static void PrintHeader(Configuration.BenchmarkOptions options)
    {
        AnsiConsole.Write(new FigletText("PG Insert Benchmark").Color(Color.Blue));
        
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]Configuration:[/]");
        
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Parameter")
            .AddColumn("Value");

        table.AddRow("Total Rows", options.TotalRows.ToString("N0"));
        table.AddRow("Batch Size", options.BatchSize.ToString("N0"));
        table.AddRow("Iterations", options.Iterations.ToString());
        table.AddRow("Warmup Iterations", options.WarmupIterations.ToString());
        table.AddRow("Collision Rate", $"{options.CollisionRate:P1}");
        table.AddRow("Cleanup Before/After", $"{options.CleanupBeforeRun}/{options.CleanupAfterRun}");
        table.AddRow("EF Optimizations", $"NoAutoDetect={options.EfDisableAutoDetect}, NoTracking={options.EfUseNoTracking}, ClearTracker={options.EfClearTrackerPerBatch}");
        table.AddRow("Strategies", options.Strategies);

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
    }

    public static void PrintStrategyStart(string strategyName, string variant)
    {
        AnsiConsole.MarkupLine($"[bold yellow]▶ Running:[/] {strategyName} ({variant})");
    }

    public static void PrintWarmupStart()
    {
        AnsiConsole.MarkupLine("[dim]  Warming up...[/]");
    }

    public static void PrintIterationStart(int iteration, int total)
    {
        AnsiConsole.MarkupLine($"[dim]  Iteration {iteration}/{total}...[/]");
    }

    public static void PrintStrategyResult(StrategyResult result)
    {
        AnsiConsole.MarkupLine($"[bold green]✓ Complete:[/] {result.StrategyName} ({result.Variant})");
        
        var table = new Table()
            .Border(TableBorder.Simple)
            .AddColumn("Metric")
            .AddColumn("Value");

        table.AddRow("Total Duration", $"{result.TotalDuration.TotalSeconds:F2}s");
        table.AddRow("Rows/Second", $"{result.RowsPerSecond:N0}");
        table.AddRow("Avg Batch Time", $"{result.AverageBatchMs:F2}ms");
        table.AddRow("P95 Batch Time", $"{result.P95BatchMs:F2}ms");
        table.AddRow("StdDev Batch Time", $"{result.StdDevBatchMs:F2}ms");
        table.AddRow("GC Collections (0/1/2)", $"{result.Gen0Collections}/{result.Gen1Collections}/{result.Gen2Collections}");
        table.AddRow("Total Allocated", FormatBytes(result.TotalAllocatedBytes));
        table.AddRow("Peak Working Set", FormatBytes(result.PeakWorkingSet));
        table.AddRow("CPU Time", $"{result.TotalCpuTime.TotalMilliseconds:F0}ms");

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
    }

    public static void PrintAggregateResults(List<(string Name, string Variant, List<StrategyResult> Results)> allResults)
    {
        AnsiConsole.MarkupLine("[bold underline]📊 Aggregate Results Summary[/]");
        AnsiConsole.WriteLine();

        var table = new Table()
            .Border(TableBorder.Double)
            .Title("[bold]Performance Comparison[/]")
            .AddColumn(new TableColumn("Strategy").Centered())
            .AddColumn(new TableColumn("Variant").Centered())
            .AddColumn(new TableColumn("Avg Duration").RightAligned())
            .AddColumn(new TableColumn("Avg Rows/s").RightAligned())
            .AddColumn(new TableColumn("Avg Batch (ms)").RightAligned())
            .AddColumn(new TableColumn("P95 Batch (ms)").RightAligned())
            .AddColumn(new TableColumn("GC (0/1/2)").Centered())
            .AddColumn(new TableColumn("Allocated").RightAligned());

        // Find best performance for highlighting
        var bestRowsPerSecond = allResults.Max(r => r.Results.Average(x => x.RowsPerSecond));

        foreach (var (name, variant, results) in allResults)
        {
            var avgDuration = TimeSpan.FromMilliseconds(results.Average(r => r.TotalDuration.TotalMilliseconds));
            var avgRowsPerSecond = results.Average(r => r.RowsPerSecond);
            var avgBatchMs = results.Average(r => r.AverageBatchMs);
            var avgP95BatchMs = results.Average(r => r.P95BatchMs);
            var avgGen0 = results.Average(r => r.Gen0Collections);
            var avgGen1 = results.Average(r => r.Gen1Collections);
            var avgGen2 = results.Average(r => r.Gen2Collections);
            var avgAllocated = (long)results.Average(r => r.TotalAllocatedBytes);

            var isBest = Math.Abs(avgRowsPerSecond - bestRowsPerSecond) < 0.01;
            var rowColor = isBest ? "green" : "white";

            table.AddRow(
                $"[{rowColor}]{name}[/]",
                $"[{rowColor}]{variant}[/]",
                $"[{rowColor}]{avgDuration.TotalSeconds:F2}s[/]",
                $"[{rowColor}]{avgRowsPerSecond:N0}[/]",
                $"[{rowColor}]{avgBatchMs:F2}[/]",
                $"[{rowColor}]{avgP95BatchMs:F2}[/]",
                $"[{rowColor}]{avgGen0:F0}/{avgGen1:F0}/{avgGen2:F0}[/]",
                $"[{rowColor}]{FormatBytes(avgAllocated)}[/]"
            );
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        // Print winner
        var winner = allResults.OrderByDescending(r => r.Results.Average(x => x.RowsPerSecond)).First();
        AnsiConsole.MarkupLine($"[bold green]🏆 Winner:[/] {winner.Name} ({winner.Variant}) with {winner.Results.Average(r => r.RowsPerSecond):N0} rows/s");
        AnsiConsole.WriteLine();
    }

    public static void PrintError(string message, Exception? exception = null)
    {
        AnsiConsole.MarkupLine($"[bold red]✗ Error:[/] {message}");
        if (exception != null)
        {
            AnsiConsole.WriteException(exception, ExceptionFormats.ShortenEverything);
        }
    }

    public static void PrintCleanupStart(string runId)
    {
        AnsiConsole.MarkupLine($"[dim]  Cleaning up data for run {runId}...[/]");
    }

    public static void PrintCleanupComplete()
    {
        AnsiConsole.MarkupLine("[dim]  Cleanup complete.[/]");
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:F2} GB",
            >= 1_048_576 => $"{bytes / 1_048_576.0:F2} MB",
            >= 1_024 => $"{bytes / 1_024.0:F2} KB",
            _ => $"{bytes} B"
        };
    }
}
