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
/// 
/// Variants:
/// - NextValLoop_MultiRow: Uses nextval() loop + multi-row VALUES insert
/// - NextValLoop_Unnest: Uses nextval() loop + UNNEST arrays insert
/// - NextValLoop_BulkCopy: Uses nextval() loop + COPY binary protocol
/// - RangeReservation_MultiRow: Uses setval() range + multi-row VALUES insert
/// - RangeReservation_Unnest: Uses setval() range + UNNEST arrays insert  
/// - RangeReservation_BulkCopy: Uses setval() range + COPY binary protocol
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
                if (variant == PreAllocVariant.SingleStatement_CteUnnest)
                {
                    // MOST OPTIMIZED: Single statement that allocates IDs and inserts both tables
                    var movements = generator.GenerateBatch(batchIndex, currentBatchSize);
                    await InsertWithSingleStatementCteAsync(connection, movements, cancellationToken);
                }
                else
                {
                    // Pre-allocate IDs - now returns just the startId for efficiency
                    var startId = IsNextValLoopVariant(variant)
                        ? await AllocateIdsWithNextValLoopAsync(connection, currentBatchSize, cancellationToken)
                        : await AllocateIdsWithRangeReservationAsync(connection, currentBatchSize, cancellationToken);

                    // Generate movements with startId (IDs are generated sequentially from startId)
                    var movements = generator.GenerateBatchWithIds(batchIndex, currentBatchSize, startId);

                    // Insert using the appropriate method based on variant
                    await InsertWithPreAllocatedIdsAsync(connection, movements, variant, cancellationToken);
                }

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
    /// Helper to determine if the variant uses NextValLoop for ID allocation.
    /// </summary>
    private static bool IsNextValLoopVariant(PreAllocVariant v) => v switch
    {
        PreAllocVariant.NextValLoop_MultiRow => true,
        PreAllocVariant.NextValLoop_Unnest => true,
        PreAllocVariant.NextValLoop_BulkCopy => true,
        PreAllocVariant.NextValLoop_CteUnnest => true,
        _ => false
    };

    /// <summary>
    /// Helper to determine if the variant uses optimized CTE approach (single statement for both tables).
    /// </summary>
    private static bool IsCteOptimizedVariant(PreAllocVariant v) => v switch
    {
        PreAllocVariant.NextValLoop_CteUnnest => true,
        PreAllocVariant.RangeReservation_CteUnnest => true,
        PreAllocVariant.SingleStatement_CteUnnest => true,
        _ => false
    };

    /// <summary>
    /// Gets the insert method type from the variant.
    /// </summary>
    private static InsertMethod GetInsertMethod(PreAllocVariant v) => v switch
    {
        PreAllocVariant.NextValLoop_MultiRow or PreAllocVariant.RangeReservation_MultiRow => InsertMethod.MultiRow,
        PreAllocVariant.NextValLoop_Unnest or PreAllocVariant.RangeReservation_Unnest => InsertMethod.Unnest,
        PreAllocVariant.NextValLoop_BulkCopy or PreAllocVariant.RangeReservation_BulkCopy => InsertMethod.BulkCopy,
        PreAllocVariant.NextValLoop_CteUnnest or PreAllocVariant.RangeReservation_CteUnnest or PreAllocVariant.SingleStatement_CteUnnest => InsertMethod.CteUnnest,
        _ => InsertMethod.MultiRow
    };

    /// <summary>
    /// Allocates IDs by calling nextval() in a loop on the server.
    /// This is the safest approach as it properly advances the sequence.
    /// Returns only the first ID - subsequent IDs are sequential (startId + i).
    /// </summary>
    private static async Task<long> AllocateIdsWithNextValLoopAsync(
        NpgsqlConnection connection,
        int count,
        CancellationToken cancellationToken)
    {
        // Use generate_series to call nextval N times, returning MIN to get the start ID
        const string sql = """
            SELECT MIN(nextval(pg_get_serial_sequence('public.movement', 'id')))
            FROM generate_series(1, $1);
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = count });

        var startId = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        return startId;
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
    /// Returns only the first ID - subsequent IDs are sequential (startId + i).
    /// </summary>
    private static async Task<long> AllocateIdsWithRangeReservationAsync(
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
        return startId;
    }

    /// <summary>
    /// Dispatcher for insert methods based on variant.
    /// </summary>
    private static async Task InsertWithPreAllocatedIdsAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        PreAllocVariant variant,
        CancellationToken cancellationToken)
    {
        var insertMethod = GetInsertMethod(variant);
        switch (insertMethod)
        {
            case InsertMethod.MultiRow:
                await InsertWithMultiRowAsync(connection, movements, cancellationToken);
                break;
            case InsertMethod.Unnest:
                await InsertWithUnnestAsync(connection, movements, cancellationToken);
                break;
            case InsertMethod.BulkCopy:
                await InsertWithBulkCopyAsync(connection, movements, cancellationToken);
                break;
            case InsertMethod.CteUnnest:
                await InsertWithCteUnnestAsync(connection, movements, cancellationToken);
                break;
        }
    }

    /// <summary>
    /// Multi-row VALUES insert with OVERRIDING SYSTEM VALUE.
    /// </summary>
    private static async Task InsertWithMultiRowAsync(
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

    /// <summary>
    /// UNNEST arrays insert with OVERRIDING SYSTEM VALUE.
    /// More efficient than multi-row for larger batches as PostgreSQL parses once.
    /// </summary>
    private static async Task InsertWithUnnestAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Prepare arrays for unnest
        var ids = movements.Select(m => m.Id).ToArray();
        var acquirerIds = movements.Select(m => m.AcquirerId).ToArray();
        var providerKeys = movements.Select(m => m.ProviderKey).ToArray();
        var merchantSubsetIds = movements.Select(m => m.MerchantSubsetId).ToArray();
        var movementCategoryIds = movements.Select(m => m.MovementCategoryId).ToArray();
        var sourceKeys = movements.Select(m => m.SourceKey).ToArray();
        var externalKeys = movements.Select(m => m.ExternalKey).ToArray();
        var financialSchemeIds = movements.Select(m => m.FinancialSchemeId).ToArray();
        var amounts = movements.Select(m => m.Amount).ToArray();
        var accrualDates = movements.Select(m => m.AccrualDate).ToArray();
        var originalDueDates = movements.Select(m => m.OriginalDueDate).ToArray();
        var dueDates = movements.Select(m => m.DueDate).ToArray();
        var scheduleItemNumbers = movements.Select(m => m.ScheduleItemNumber).ToArray();
        var currencies = movements.Select(m => m.Currency).ToArray();
        var createdAts = movements.Select(m => m.CreatedAt).ToArray();

        const string movementSql = """
            INSERT INTO public.movement (
                id, acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                source_key, external_key, financial_scheme_id, amount, accrual_date,
                original_due_date, due_date, schedule_item_number, currency, created_at
            ) OVERRIDING SYSTEM VALUE
            SELECT * FROM unnest(
                $1::bigint[],
                $2::bigint[],
                $3::varchar(32)[],
                $4::bigint[],
                $5::smallint[],
                $6::varchar(32)[],
                $7::varchar(32)[],
                $8::smallint[],
                $9::numeric(24,8)[],
                $10::timestamptz[],
                $11::date[],
                $12::date[],
                $13::smallint[],
                $14::smallint[],
                $15::timestamptz[]
            );
            """;

        await using var movementCmd = new NpgsqlCommand(movementSql, connection);
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = ids });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = acquirerIds });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = providerKeys });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = merchantSubsetIds });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = movementCategoryIds });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = sourceKeys });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = externalKeys });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = financialSchemeIds });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = amounts });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = accrualDates });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = originalDueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = dueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = scheduleItemNumbers });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = currencies });
        movementCmd.Parameters.Add(new NpgsqlParameter { Value = createdAts });

        await movementCmd.ExecuteNonQueryAsync(cancellationToken);

        // Mutable table insert with UNNEST
        var mutableIds = movements.Select(m => m.Id).ToArray();
        var mutableMerchantSubsetIds = movements.Select(m => m.Mutable!.MerchantSubsetId).ToArray();
        var mutableDueDates = movements.Select(m => m.Mutable!.DueDate).ToArray();
        var mutableBalanceKeys = movements.Select(m => m.Mutable!.BalanceKey).ToArray();

        const string mutableSql = """
            INSERT INTO public.movement_mutable (id, merchant_subset_id, due_date, balance_key)
            SELECT * FROM unnest(
                $1::bigint[],
                $2::bigint[],
                $3::date[],
                $4::uuid[]
            );
            """;

        await using var mutableCmd = new NpgsqlCommand(mutableSql, connection);
        mutableCmd.Parameters.Add(new NpgsqlParameter { Value = mutableIds });
        mutableCmd.Parameters.Add(new NpgsqlParameter { Value = mutableMerchantSubsetIds });
        mutableCmd.Parameters.Add(new NpgsqlParameter { Value = mutableDueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        mutableCmd.Parameters.Add(new NpgsqlParameter { Value = mutableBalanceKeys, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });

        await mutableCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// COPY binary protocol insert - fastest method for bulk data.
    /// Uses PostgreSQL's native binary COPY for maximum throughput.
    /// </summary>
    private static async Task InsertWithBulkCopyAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Movement table - use COPY with explicit column order
        await using (var writer = await connection.BeginBinaryImportAsync(
            "COPY public.movement (id, acquirer_id, provider_key, merchant_subset_id, movement_category_id, " +
            "source_key, external_key, financial_scheme_id, amount, accrual_date, " +
            "original_due_date, due_date, schedule_item_number, currency, created_at) FROM STDIN (FORMAT BINARY)",
            cancellationToken))
        {
            foreach (var m in movements)
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(m.Id, NpgsqlDbType.Bigint, cancellationToken);
                await writer.WriteAsync(m.AcquirerId, NpgsqlDbType.Bigint, cancellationToken);
                await writer.WriteAsync(m.ProviderKey, NpgsqlDbType.Varchar, cancellationToken);
                await writer.WriteAsync(m.MerchantSubsetId, NpgsqlDbType.Bigint, cancellationToken);
                await writer.WriteAsync(m.MovementCategoryId, NpgsqlDbType.Smallint, cancellationToken);
                if (m.SourceKey != null)
                    await writer.WriteAsync(m.SourceKey, NpgsqlDbType.Varchar, cancellationToken);
                else
                    await writer.WriteNullAsync(cancellationToken);
                await writer.WriteAsync(m.ExternalKey, NpgsqlDbType.Varchar, cancellationToken);
                await writer.WriteAsync(m.FinancialSchemeId, NpgsqlDbType.Smallint, cancellationToken);
                await writer.WriteAsync(m.Amount, NpgsqlDbType.Numeric, cancellationToken);
                await writer.WriteAsync(m.AccrualDate, NpgsqlDbType.TimestampTz, cancellationToken);
                if (m.OriginalDueDate.HasValue)
                    await writer.WriteAsync(m.OriginalDueDate.Value, NpgsqlDbType.Date, cancellationToken);
                else
                    await writer.WriteNullAsync(cancellationToken);
                await writer.WriteAsync(m.DueDate, NpgsqlDbType.Date, cancellationToken);
                if (m.ScheduleItemNumber.HasValue)
                    await writer.WriteAsync(m.ScheduleItemNumber.Value, NpgsqlDbType.Smallint, cancellationToken);
                else
                    await writer.WriteNullAsync(cancellationToken);
                await writer.WriteAsync(m.Currency, NpgsqlDbType.Smallint, cancellationToken);
                await writer.WriteAsync(m.CreatedAt, NpgsqlDbType.TimestampTz, cancellationToken);
            }

            await writer.CompleteAsync(cancellationToken);
        }

        // Mutable table
        await using (var writer = await connection.BeginBinaryImportAsync(
            "COPY public.movement_mutable (id, merchant_subset_id, due_date, balance_key) FROM STDIN (FORMAT BINARY)",
            cancellationToken))
        {
            foreach (var m in movements)
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(m.Id, NpgsqlDbType.Bigint, cancellationToken);
                await writer.WriteAsync(m.Mutable!.MerchantSubsetId, NpgsqlDbType.Bigint, cancellationToken);
                await writer.WriteAsync(m.Mutable.DueDate, NpgsqlDbType.Date, cancellationToken);
                if (m.Mutable.BalanceKey.HasValue)
                    await writer.WriteAsync(m.Mutable.BalanceKey.Value, NpgsqlDbType.Uuid, cancellationToken);
                else
                    await writer.WriteNullAsync(cancellationToken);
            }

            await writer.CompleteAsync(cancellationToken);
        }
    }

    /// <summary>
    /// OPTIMIZED: CTE-based UNNEST insert that combines both tables in a single SQL statement.
    /// This reduces round-trips from 2 to 1, matching the CTE strategy's efficiency.
    /// Uses OVERRIDING SYSTEM VALUE to insert pre-allocated IDs.
    /// </summary>
    private static async Task InsertWithCteUnnestAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Prepare arrays for unnest
        var ids = movements.Select(m => m.Id).ToArray();
        var acquirerIds = movements.Select(m => m.AcquirerId).ToArray();
        var providerKeys = movements.Select(m => m.ProviderKey).ToArray();
        var merchantSubsetIds = movements.Select(m => m.MerchantSubsetId).ToArray();
        var movementCategoryIds = movements.Select(m => m.MovementCategoryId).ToArray();
        var sourceKeys = movements.Select(m => m.SourceKey).ToArray();
        var externalKeys = movements.Select(m => m.ExternalKey).ToArray();
        var financialSchemeIds = movements.Select(m => m.FinancialSchemeId).ToArray();
        var amounts = movements.Select(m => m.Amount).ToArray();
        var accrualDates = movements.Select(m => m.AccrualDate).ToArray();
        var originalDueDates = movements.Select(m => m.OriginalDueDate).ToArray();
        var dueDates = movements.Select(m => m.DueDate).ToArray();
        var scheduleItemNumbers = movements.Select(m => m.ScheduleItemNumber).ToArray();
        var currencies = movements.Select(m => m.Currency).ToArray();
        var createdAts = movements.Select(m => m.CreatedAt).ToArray();

        // Single CTE statement that inserts into both tables
        const string sql = """
            WITH inserted_movements AS (
                INSERT INTO public.movement (
                    id, acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                    source_key, external_key, financial_scheme_id, amount, accrual_date,
                    original_due_date, due_date, schedule_item_number, currency, created_at
                ) OVERRIDING SYSTEM VALUE
                SELECT * FROM unnest(
                    $1::bigint[],
                    $2::bigint[],
                    $3::varchar(32)[],
                    $4::bigint[],
                    $5::smallint[],
                    $6::varchar(32)[],
                    $7::varchar(32)[],
                    $8::smallint[],
                    $9::numeric(24,8)[],
                    $10::timestamptz[],
                    $11::date[],
                    $12::date[],
                    $13::smallint[],
                    $14::smallint[],
                    $15::timestamptz[]
                )
                RETURNING id, merchant_subset_id, due_date
            )
            INSERT INTO public.movement_mutable (id, merchant_subset_id, due_date, balance_key)
            SELECT id, merchant_subset_id, due_date, NULL FROM inserted_movements;
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = ids });
        cmd.Parameters.Add(new NpgsqlParameter { Value = acquirerIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = providerKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = merchantSubsetIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = movementCategoryIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = sourceKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = externalKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = financialSchemeIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = amounts });
        cmd.Parameters.Add(new NpgsqlParameter { Value = accrualDates });
        cmd.Parameters.Add(new NpgsqlParameter { Value = originalDueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = dueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = scheduleItemNumbers });
        cmd.Parameters.Add(new NpgsqlParameter { Value = currencies });
        cmd.Parameters.Add(new NpgsqlParameter { Value = createdAts });

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// MOST OPTIMIZED: Single SQL statement that allocates IDs via generate_series + nextval
    /// and inserts into both tables. Only 1 round-trip total!
    /// This is the ultimate optimization - matches CTE strategy's approach but with explicit ID control.
    /// </summary>
    private static async Task InsertWithSingleStatementCteAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Prepare arrays for unnest (without IDs - they'll be generated in the query)
        var acquirerIds = movements.Select(m => m.AcquirerId).ToArray();
        var providerKeys = movements.Select(m => m.ProviderKey).ToArray();
        var merchantSubsetIds = movements.Select(m => m.MerchantSubsetId).ToArray();
        var movementCategoryIds = movements.Select(m => m.MovementCategoryId).ToArray();
        var sourceKeys = movements.Select(m => m.SourceKey).ToArray();
        var externalKeys = movements.Select(m => m.ExternalKey).ToArray();
        var financialSchemeIds = movements.Select(m => m.FinancialSchemeId).ToArray();
        var amounts = movements.Select(m => m.Amount).ToArray();
        var accrualDates = movements.Select(m => m.AccrualDate).ToArray();
        var originalDueDates = movements.Select(m => m.OriginalDueDate).ToArray();
        var dueDates = movements.Select(m => m.DueDate).ToArray();
        var scheduleItemNumbers = movements.Select(m => m.ScheduleItemNumber).ToArray();
        var currencies = movements.Select(m => m.Currency).ToArray();
        var createdAts = movements.Select(m => m.CreatedAt).ToArray();

        // Single statement: Generate IDs with ROW_NUMBER + sequence, insert both tables
        // This is functionally identical to CTE Unnest but demonstrates pre-allocated ID approach
        const string sql = """
            WITH 
            data_with_ids AS (
                SELECT 
                    nextval(pg_get_serial_sequence('public.movement', 'id')) as id,
                    acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                    source_key, external_key, financial_scheme_id, amount, accrual_date,
                    original_due_date, due_date, schedule_item_number, currency, created_at
                FROM unnest(
                    $1::bigint[],
                    $2::varchar(32)[],
                    $3::bigint[],
                    $4::smallint[],
                    $5::varchar(32)[],
                    $6::varchar(32)[],
                    $7::smallint[],
                    $8::numeric(24,8)[],
                    $9::timestamptz[],
                    $10::date[],
                    $11::date[],
                    $12::smallint[],
                    $13::smallint[],
                    $14::timestamptz[]
                ) AS t(
                    acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                    source_key, external_key, financial_scheme_id, amount, accrual_date,
                    original_due_date, due_date, schedule_item_number, currency, created_at
                )
            ),
            inserted_movements AS (
                INSERT INTO public.movement (
                    id, acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                    source_key, external_key, financial_scheme_id, amount, accrual_date,
                    original_due_date, due_date, schedule_item_number, currency, created_at
                ) OVERRIDING SYSTEM VALUE
                SELECT * FROM data_with_ids
                RETURNING id, merchant_subset_id, due_date
            )
            INSERT INTO public.movement_mutable (id, merchant_subset_id, due_date, balance_key)
            SELECT id, merchant_subset_id, due_date, NULL FROM inserted_movements;
            """;

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = acquirerIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = providerKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = merchantSubsetIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = movementCategoryIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = sourceKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = externalKeys });
        cmd.Parameters.Add(new NpgsqlParameter { Value = financialSchemeIds });
        cmd.Parameters.Add(new NpgsqlParameter { Value = amounts });
        cmd.Parameters.Add(new NpgsqlParameter { Value = accrualDates });
        cmd.Parameters.Add(new NpgsqlParameter { Value = originalDueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = dueDates, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = scheduleItemNumbers });
        cmd.Parameters.Add(new NpgsqlParameter { Value = currencies });
        cmd.Parameters.Add(new NpgsqlParameter { Value = createdAts });

        await cmd.ExecuteNonQueryAsync(cancellationToken);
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
    /// Uses nextval() in a loop + multi-row VALUES insert.
    /// Safe sequence allocation, standard insert method.
    /// </summary>
    NextValLoop_MultiRow,

    /// <summary>
    /// Uses nextval() in a loop + UNNEST arrays insert.
    /// Safe sequence allocation, more efficient parsing for large batches.
    /// </summary>
    NextValLoop_Unnest,

    /// <summary>
    /// Uses nextval() in a loop + COPY binary protocol.
    /// Safe sequence allocation, fastest insert method.
    /// </summary>
    NextValLoop_BulkCopy,

    /// <summary>
    /// Reserves a range with setval() + multi-row VALUES insert.
    /// Faster allocation but not safe for concurrent writers.
    /// </summary>
    RangeReservation_MultiRow,

    /// <summary>
    /// Reserves a range with setval() + UNNEST arrays insert.
    /// Faster allocation but not safe for concurrent writers.
    /// </summary>
    RangeReservation_Unnest,

    /// <summary>
    /// Reserves a range with setval() + COPY binary protocol.
    /// Fastest combination but not safe for concurrent writers.
    /// </summary>
    RangeReservation_BulkCopy,

    /// <summary>
    /// OPTIMIZED: Uses nextval() loop + CTE UNNEST that combines both inserts in single statement.
    /// Reduces round-trips from 3 to 2 (allocate + combined insert).
    /// </summary>
    NextValLoop_CteUnnest,

    /// <summary>
    /// OPTIMIZED: Reserves a range with setval() + CTE UNNEST that combines both inserts.
    /// Reduces round-trips from 3 to 2 (allocate + combined insert).
    /// </summary>
    RangeReservation_CteUnnest,

    /// <summary>
    /// MOST OPTIMIZED: Single SQL statement that allocates IDs and inserts both tables.
    /// Uses generate_series + nextval inside CTE. Only 1 round-trip total!
    /// </summary>
    SingleStatement_CteUnnest
}

/// <summary>
/// Insert method type for pre-allocated ID strategy.
/// </summary>
internal enum InsertMethod
{
    MultiRow,
    Unnest,
    BulkCopy,
    CteUnnest
}
