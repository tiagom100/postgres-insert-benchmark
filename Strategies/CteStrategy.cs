using System.Diagnostics;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using PostgresInsertBenchmark.DataGeneration;

namespace PostgresInsertBenchmark.Strategies;

/// <summary>
/// Strategy B: CTE-based insertion using NpgsqlCommand.
/// Uses a single SQL statement per batch with CTE + RETURNING.
/// </summary>
public class CteStrategy(string connectionString, CteVariant variant) : IInsertStrategy
{
    public string Name => "CTE";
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
            var movements = generator.GenerateBatch(batchIndex, currentBatchSize);

            var memoryBefore = GC.GetTotalMemory(forceFullCollection: false);
            var batchStopwatch = Stopwatch.StartNew();

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            try
            {
                if (variant == CteVariant.MultiRowValues)
                {
                    await InsertWithMultiRowValuesAsync(connection, movements, cancellationToken);
                }
                else
                {
                    await InsertWithUnnestAsync(connection, movements, cancellationToken);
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

    private static async Task InsertWithMultiRowValuesAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Build multirow VALUES clause with CTE using positional parameters
        var sql = new StringBuilder();
        sql.AppendLine("WITH inserted_movements AS (");
        sql.AppendLine("    INSERT INTO public.movement (");
        sql.AppendLine("        acquirer_id, provider_key, merchant_subset_id, movement_category_id,");
        sql.AppendLine("        source_key, external_key, financial_scheme_id, amount, accrual_date,");
        sql.AppendLine("        original_due_date, due_date, schedule_item_number, currency, created_at");
        sql.AppendLine("    ) VALUES ");

        var valuesClauses = new List<string>();
        var paramIndex = 1;

        for (var i = 0; i < movements.Count; i++)
        {
            // 14 parameters per row
            var startParam = paramIndex;
            valuesClauses.Add($"(${startParam}, ${startParam + 1}, ${startParam + 2}, ${startParam + 3}, ${startParam + 4}, ${startParam + 5}, ${startParam + 6}, ${startParam + 7}, ${startParam + 8}, ${startParam + 9}, ${startParam + 10}, ${startParam + 11}, ${startParam + 12}, ${startParam + 13})");
            paramIndex += 14;
        }

        sql.AppendLine(string.Join(",\n    ", valuesClauses));
        sql.AppendLine("    RETURNING id, merchant_subset_id, due_date");
        sql.AppendLine(")");
        sql.AppendLine("INSERT INTO public.movement_mutable (id, merchant_subset_id, due_date, balance_key)");
        sql.AppendLine("SELECT id, merchant_subset_id, due_date, NULL FROM inserted_movements;");

        await using var cmd = new NpgsqlCommand(sql.ToString(), connection);

        foreach (var m in movements)
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.AcquirerId });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.ProviderKey });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.MerchantSubsetId });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.MovementCategoryId });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.SourceKey ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.ExternalKey });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.FinancialSchemeId });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.Amount });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.AccrualDate });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.OriginalDueDate ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Date });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.DueDate, NpgsqlDbType = NpgsqlDbType.Date });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)m.ScheduleItemNumber ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.Currency });
            cmd.Parameters.Add(new NpgsqlParameter { Value = m.CreatedAt });
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertWithUnnestAsync(
        NpgsqlConnection connection,
        List<Entities.Movement> movements,
        CancellationToken cancellationToken)
    {
        // Prepare arrays for unnest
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

        const string sql = """
            WITH inserted_movements AS (
                INSERT INTO public.movement (
                    acquirer_id, provider_key, merchant_subset_id, movement_category_id,
                    source_key, external_key, financial_scheme_id, amount, accrual_date,
                    original_due_date, due_date, schedule_item_number, currency, created_at
                )
                SELECT * FROM unnest(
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
                )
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

public enum CteVariant
{
    MultiRowValues,
    Unnest
}
