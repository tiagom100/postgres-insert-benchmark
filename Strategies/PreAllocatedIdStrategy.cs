using System.Diagnostics;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using PostgresInsertBenchmark.DataGeneration;

namespace PostgresInsertBenchmark.Strategies;

/// <summary>
/// Strategy C: Bulk insert with pre-allocated IDs from sequence/identity.
/// Pre-fetches IDs before inserting, allowing parallel inserts to both tables.
/// 
/// IMPORTANT: Uses OVERRIDING SYSTEM VALUE to insert manual IDs into GENERATED ALWAYS columns.
/// </summary>
public class PreAllocatedIdStrategy(string connectionString, PreAllocVariant variant) : IInsertStrategy
{
    public string Name => "PreAllocatedId";
    public string Variant => variant.ToString();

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

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var currentBatchSize = Math.Min(batchSize, totalRows - (batchIndex * batchSize));
            
            var memoryBefore = GC.GetTotalMemory(forceFullCollection: false);
            var batchStopwatch = Stopwatch.StartNew();

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            try
            {
                // Pre-allocate IDs
                var preAllocatedIds = variant == PreAllocVariant.NextValLoop
                    ? await AllocateIdsWithNextValLoopAsync(connection, currentBatchSize, cancellationToken)
                    : await AllocateIdsWithRangeReservationAsync(connection, currentBatchSize, cancellationToken);

                // Generate movements with pre-allocated IDs
                var movements = generator.GenerateBatchWithIds(batchIndex, currentBatchSize, preAllocatedIds);

                // Insert using OVERRIDING SYSTEM VALUE
                await InsertWithPreAllocatedIdsAsync(connection, movements, cancellationToken);

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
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

    /// <summary>
    /// Allocates IDs by calling nextval() in a loop on the server.
    /// This is the safest approach as it properly advances the sequence.
    /// </summary>
    private static async Task<long[]> AllocateIdsWithNextValLoopAsync(
        NpgsqlConnection connection,
        int count,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT nextval(pg_get_serial_sequence('public.movement', 'id'))
            FROM generate_series(1, $1);
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = count });

        var ids = new List<long>(count);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids.ToArray();
    }

    /// <summary>
    /// Allocates IDs by reserving a range using setval().
    /// 
    /// WARNING: This approach has risks in concurrent scenarios:
    /// 1. Reading last_value and incrementing is not atomic
    /// 2. Another process could call nextval() between read and setval()
    /// 3. Should only be used in single-writer scenarios or with proper locking
    /// 
    /// However, it's faster than nextval loop as it requires only 2 queries instead of N.
    /// </summary>
    private static async Task<long[]> AllocateIdsWithRangeReservationAsync(
        NpgsqlConnection connection,
        int count,
        CancellationToken cancellationToken)
    {
        // Get the sequence name
        const string seqNameSql = "SELECT pg_get_serial_sequence('public.movement', 'id');";
        await using var seqCmd = new NpgsqlCommand(seqNameSql, connection);
        var seqName = (string)(await seqCmd.ExecuteScalarAsync(cancellationToken))!;

        // Get current value and reserve range atomically using setval
        // Note: setval returns the value AFTER setting, and is_called=true means next nextval will return value+1
        var reserveSql = $"""
            SELECT setval('{seqName}', 
                (SELECT COALESCE(last_value, 0) + $1 FROM {seqName}), 
                true
            ) - $1 + 1 AS start_id;
            """;

        await using var reserveCmd = new NpgsqlCommand(reserveSql, connection);
        reserveCmd.Parameters.Add(new NpgsqlParameter { Value = count });
        
        var startId = (long)(await reserveCmd.ExecuteScalarAsync(cancellationToken))!;

        // Generate the ID range
        var ids = new long[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = startId + i;
        }

        return ids;
    }

    private static async Task InsertWithPreAllocatedIdsAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Build multirow INSERT with OVERRIDING SYSTEM VALUE using positional parameters
        var movementSql = new StringBuilder();
        movementSql.AppendLine("INSERT INTO public.movement (");
        movementSql.AppendLine("    id, acquirer_id, provider_key, merchant_subset_id, movement_category_id,");
        movementSql.AppendLine("    source_key, external_key, financial_scheme_id, amount, accrual_date,");
        movementSql.AppendLine("    original_due_date, due_date, schedule_item_number, currency, created_at");
        movementSql.AppendLine(") OVERRIDING SYSTEM VALUE VALUES ");

        var movementValuesClauses = new List<string>();
        var paramIndex = 1;

        for (var i = 0; i < movements.Count; i++)
        {
            // 15 parameters per row (including id)
            var startParam = paramIndex;
            movementValuesClauses.Add($"(${startParam}, ${startParam + 1}, ${startParam + 2}, ${startParam + 3}, ${startParam + 4}, ${startParam + 5}, ${startParam + 6}, ${startParam + 7}, ${startParam + 8}, ${startParam + 9}, ${startParam + 10}, ${startParam + 11}, ${startParam + 12}, ${startParam + 13}, ${startParam + 14})");
            paramIndex += 15;
        }

        movementSql.AppendLine(string.Join(",\n    ", movementValuesClauses));
        movementSql.Append(';');

        await using var movementCmd = new NpgsqlCommand(movementSql.ToString(), connection);

        foreach (var m in movements)
        {
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.Id });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.AcquirerId });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.ProviderKey });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.MerchantSubsetId });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.MovementCategoryId });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.SourceKey ?? DBNull.Value });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.ExternalKey });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.FinancialSchemeId });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.Amount });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.AccrualDate });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.OriginalDueDate ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Date });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.DueDate, NpgsqlDbType = NpgsqlDbType.Date });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.ScheduleItemNumber ?? DBNull.Value });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.Currency });
            movementCmd.Parameters.Add(new NpgsqlParameter { Value = m.CreatedAt });
        }

        await movementCmd.ExecuteNonQueryAsync(cancellationToken);

        // Build mutable insert
        var mutableSql = new StringBuilder();
        mutableSql.AppendLine("INSERT INTO public.movement_mutable (id, merchant_subset_id, due_date, balance_key) VALUES ");

        var mutableValuesClauses = new List<string>();
        paramIndex = 1;

        for (var i = 0; i < movements.Count; i++)
        {
            // 4 parameters per row
            var startParam = paramIndex;
            mutableValuesClauses.Add($"(${startParam}, ${startParam + 1}, ${startParam + 2}, ${startParam + 3})");
            paramIndex += 4;
        }

        mutableSql.AppendLine(string.Join(",\n    ", mutableValuesClauses));
        mutableSql.Append(';');

        await using var mutableCmd = new NpgsqlCommand(mutableSql.ToString(), connection);

        foreach (var m in movements)
        {
            mutableCmd.Parameters.Add(new NpgsqlParameter { Value = m.Id });
            mutableCmd.Parameters.Add(new NpgsqlParameter { Value = m.Mutable!.MerchantSubsetId });
            mutableCmd.Parameters.Add(new NpgsqlParameter { Value = m.Mutable.DueDate, NpgsqlDbType = NpgsqlDbType.Date });
            mutableCmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.Mutable.BalanceKey ?? DBNull.Value });
        }

        await mutableCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CleanupAsync(string runId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        // Use truncated runId to match the generator
        var truncatedRunId = runId.Length > 8 ? runId[..8] : runId;
        var prefix = $"B-{truncatedRunId}-%";

        await using var cmd1 = new NpgsqlCommand(
            """
            DELETE FROM public.movement_mutable 
            WHERE id IN (SELECT id FROM public.movement WHERE external_key LIKE $1)
            """,
            connection);
        cmd1.Parameters.Add(new NpgsqlParameter { Value = prefix });
        await cmd1.ExecuteNonQueryAsync(cancellationToken);

        await using var cmd2 = new NpgsqlCommand(
            "DELETE FROM public.movement WHERE external_key LIKE $1",
            connection);
        cmd2.Parameters.Add(new NpgsqlParameter { Value = prefix });
        await cmd2.ExecuteNonQueryAsync(cancellationToken);
    }
}

public enum PreAllocVariant
{
    /// <summary>
    /// Uses nextval() in a loop via generate_series.
    /// Safe but requires N sequence operations.
    /// </summary>
    NextValLoop,

    /// <summary>
    /// Reserves a range by reading last_value and calling setval().
    /// Faster but not safe for concurrent writers.
    /// Use only in single-writer scenarios or with external locking.
    /// </summary>
    RangeReservation
}
