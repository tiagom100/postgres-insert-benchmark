using Microsoft.Extensions.Configuration;
using PostgresInsertBenchmark.Configuration;
using PostgresInsertBenchmark.Reporting;
using PostgresInsertBenchmark.Runner;
using Spectre.Console;

// Build configuration from multiple sources
var configuration = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
    .AddEnvironmentVariables("BENCHMARK_")
    .AddCommandLine(args, new Dictionary<string, string>
    {
        { "--connection", "Benchmark:ConnectionString" },
        { "-c", "Benchmark:ConnectionString" },
        { "--rows", "Benchmark:TotalRows" },
        { "-r", "Benchmark:TotalRows" },
        { "--batch", "Benchmark:BatchSize" },
        { "-b", "Benchmark:BatchSize" },
        { "--iterations", "Benchmark:Iterations" },
        { "-i", "Benchmark:Iterations" },
        { "--warmup", "Benchmark:WarmupIterations" },
        { "-w", "Benchmark:WarmupIterations" },
        { "--collision", "Benchmark:CollisionRate" },
        { "--cleanup-after", "Benchmark:CleanupAfterRun" },
        { "--cleanup-before", "Benchmark:CleanupBeforeRun" },
        { "--ef-no-autodetect", "Benchmark:EfDisableAutoDetect" },
        { "--ef-no-tracking", "Benchmark:EfUseNoTracking" },
        { "--ef-clear-tracker", "Benchmark:EfClearTrackerPerBatch" },
        { "--strategies", "Benchmark:Strategies" },
        { "-s", "Benchmark:Strategies" },
        { "--seed", "Benchmark:Seed" },
        { "--skip-warmup", "Benchmark:SkipWarmup" }
    })
    .Build();

// Bind configuration to options
var options = new BenchmarkOptions();
configuration.GetSection("Benchmark").Bind(options);

// Show help if requested
if (args.Contains("--help") || args.Contains("-h"))
{
    PrintHelp();
    return 0;
}

// Validate options
if (string.IsNullOrWhiteSpace(options.ConnectionString))
{
    BenchmarkReporter.PrintError("Connection string is required. Use --connection or set in appsettings.json");
    return 1;
}

if (options.TotalRows <= 0)
{
    BenchmarkReporter.PrintError("Total rows must be greater than 0");
    return 1;
}

if (options.BatchSize <= 0 || options.BatchSize > options.TotalRows)
{
    BenchmarkReporter.PrintError("Batch size must be between 1 and total rows");
    return 1;
}

// Setup cancellation
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    AnsiConsole.MarkupLine("[yellow]Cancellation requested...[/]");
    cts.Cancel();
};

// Run benchmark
try
{
    var runner = new BenchmarkRunner(options);
    await runner.RunAsync(cts.Token);
    return 0;
}
catch (OperationCanceledException)
{
    AnsiConsole.MarkupLine("[yellow]Benchmark cancelled by user.[/]");
    return 130;
}
catch (Exception ex)
{
    BenchmarkReporter.PrintError("Benchmark failed with unhandled exception", ex);
    return 1;
}

static void PrintHelp()
{
    AnsiConsole.MarkupLine("[bold]PostgreSQL Insert Benchmark[/]");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("Compares three PostgreSQL insertion strategies:");
    AnsiConsole.MarkupLine("  [blue]A) EF Core[/] - Entity Framework Core with 1:1 PK shared mapping");
    AnsiConsole.MarkupLine("  [blue]B) CTE[/] - Common Table Expression with RETURNING (multirow + unnest variants)");
    AnsiConsole.MarkupLine("  [blue]C) PreAllocated[/] - Pre-allocated IDs with OVERRIDING SYSTEM VALUE");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[bold]Usage:[/]");
    AnsiConsole.MarkupLine("  dotnet run -- [options]");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[bold]Options:[/]");
    
    var table = new Table()
        .Border(TableBorder.None)
        .HideHeaders()
        .AddColumn("Option")
        .AddColumn("Description");

    table.AddRow("-c, --connection <string>", "PostgreSQL connection string");
    table.AddRow("-r, --rows <int>", "Total rows to insert per strategy (default: 100000)");
    table.AddRow("-b, --batch <int>", "Rows per batch (default: 1000)");
    table.AddRow("-i, --iterations <int>", "Number of iterations (default: 3)");
    table.AddRow("-w, --warmup <int>", "Warmup iterations (default: 1)");
    table.AddRow("-s, --strategies <string>", "Strategies to run: All, EfCore, Cte, PreAllocated (default: All)");
    table.AddRow("--collision <double>", "Collision rate for unique index test (0.0-1.0, default: 0.0)");
    table.AddRow("--cleanup-before <bool>", "Cleanup before each run (default: true)");
    table.AddRow("--cleanup-after <bool>", "Cleanup after each run (default: true)");
    table.AddRow("--ef-no-autodetect <bool>", "EF: Disable AutoDetectChanges (default: true)");
    table.AddRow("--ef-no-tracking <bool>", "EF: Use NoTracking behavior (default: true)");
    table.AddRow("--ef-clear-tracker <bool>", "EF: Clear tracker per batch (default: true)");
    table.AddRow("--seed <int>", "Random seed for reproducibility (default: 42)");
    table.AddRow("--skip-warmup", "Skip warmup phase");
    table.AddRow("-h, --help", "Show this help message");

    AnsiConsole.Write(table);
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[bold]Examples:[/]");
    AnsiConsole.MarkupLine("  # Run all strategies with 100k rows and batch size 1000");
    AnsiConsole.MarkupLine("  [dim]dotnet run -- --rows 100000 --batch 1000[/]");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("  # Run only CTE strategy with 1M rows and batch size 10000");
    AnsiConsole.MarkupLine("  [dim]dotnet run -- --rows 1000000 --batch 10000 --strategies Cte[/]");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("  # Test with 1% collision rate");
    AnsiConsole.MarkupLine("  [dim]dotnet run -- --rows 100000 --collision 0.01[/]");
    AnsiConsole.WriteLine();
}
