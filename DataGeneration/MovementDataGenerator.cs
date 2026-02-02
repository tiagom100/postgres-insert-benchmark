using Bogus;
using PostgresInsertBenchmark.Entities;

namespace PostgresInsertBenchmark.DataGeneration;

/// <summary>
/// Generates synthetic movement data for benchmarking.
/// Produces deterministic data with configurable collision rates for unique index testing.
/// </summary>
public class MovementDataGenerator
{
    private readonly Faker _faker;
    private readonly string _runId;
    private readonly double _collisionRate;
    private readonly Random _random;
    
    // Collision pool for generating duplicates
    private readonly List<(string ExternalKey, DateTimeOffset AccrualDate, short MovementCategoryId, short? ScheduleItemNumber)> _collisionPool = [];

    /// <summary>
    /// Creates a new data generator.
    /// </summary>
    /// <param name="runId">Unique identifier for this run (used in external_key prefix)</param>
    /// <param name="collisionRate">Rate of duplicate key generation (0.0 = 0%, 0.01 = 1%, 0.05 = 5%)</param>
    /// <param name="seed">Random seed for reproducibility</param>
    public MovementDataGenerator(string runId, double collisionRate = 0.0, int seed = 42)
    {
        // Truncate runId to max 8 chars to ensure external_key fits in 32 chars
        // Format: "B-{8chars}-{10digits}" = 1+1+8+1+10 = 21 chars max
        _runId = runId.Length > 8 ? runId[..8] : runId;
        _collisionRate = collisionRate;
        _random = new Random(seed);
        _faker = new Faker("pt_BR") { Random = new Randomizer(seed) };
    }

    /// <summary>
    /// Generates a batch of movements without IDs (for EF Core and CTE strategies).
    /// </summary>
    public List<Movement> GenerateBatch(int batchIndex, int batchSize)
    {
        var movements = new List<Movement>(batchSize);
        var baseIndex = batchIndex * batchSize;

        for (var i = 0; i < batchSize; i++)
        {
            var globalIndex = baseIndex + i;
            var movement = GenerateMovement(globalIndex);
            movements.Add(movement);
        }

        return movements;
    }

    /// <summary>
    /// Generates a batch of movements with pre-assigned IDs (for pre-allocated ID strategy).
    /// IDs are generated sequentially from startId: startId, startId+1, ..., startId+batchSize-1.
    /// </summary>
    /// <param name="batchIndex">The batch index for data generation</param>
    /// <param name="batchSize">Number of movements to generate</param>
    /// <param name="startId">The first ID in the sequence</param>
    public List<Movement> GenerateBatchWithIds(int batchIndex, int batchSize, long startId)
    {
        var movements = new List<Movement>(batchSize);
        var baseIndex = batchIndex * batchSize;

        for (var i = 0; i < batchSize; i++)
        {
            var globalIndex = baseIndex + i;
            var movement = GenerateMovement(globalIndex);
            movement.Id = startId + i;
            movements.Add(movement);
        }

        return movements;
    }

    private Movement GenerateMovement(int index)
    {
        var now = DateTimeOffset.UtcNow;
        var dueDate = DateOnly.FromDateTime(DateTime.Today.AddDays(_random.Next(0, 31)));
        var merchantSubsetId = _random.Next(1, 10001);
        var movementCategoryId = (short)_random.Next(1, 11);
        var accrualDate = now.AddDays(-_random.Next(0, 30)).AddHours(-_random.Next(0, 24));
        short? scheduleItemNumber = _random.NextDouble() < 0.7 ? (short)_random.Next(1, 13) : null;

        string externalKey;

        // Check if we should create a collision
        if (_collisionRate > 0 && _collisionPool.Count > 0 && _random.NextDouble() < _collisionRate)
        {
            // Pick a random entry from collision pool to duplicate
            var collision = _collisionPool[_random.Next(_collisionPool.Count)];
            externalKey = collision.ExternalKey;
            accrualDate = collision.AccrualDate;
            movementCategoryId = collision.MovementCategoryId;
            scheduleItemNumber = collision.ScheduleItemNumber;
        }
        else
        {
            // Generate unique key: "B-{runId}-{index}" fits in 32 chars
            externalKey = $"B-{_runId}-{index:D10}";

            // Add to collision pool for potential future duplicates
            if (_collisionRate > 0 && _collisionPool.Count < 1000)
            {
                _collisionPool.Add((externalKey, accrualDate, movementCategoryId, scheduleItemNumber));
            }
        }

        var movement = new Movement
        {
            AcquirerId = 1,
            ProviderKey = "Buy4BR",
            MerchantSubsetId = merchantSubsetId,
            MovementCategoryId = movementCategoryId,
            SourceKey = _random.NextDouble() < 0.5 ? $"ATK-{_random.Next(10000, 99999)}" : null,
            ExternalKey = externalKey,
            FinancialSchemeId = (short)_random.Next(1, 6),
            Amount = GenerateRealisticAmount(),
            AccrualDate = accrualDate,
            OriginalDueDate = _random.NextDouble() < 0.5 ? dueDate : null,
            DueDate = dueDate,
            ScheduleItemNumber = scheduleItemNumber,
            Currency = 986, // BRL
            CreatedAt = now,
            Mutable = new MovementMutable
            {
                MerchantSubsetId = merchantSubsetId,
                DueDate = dueDate,
                BalanceKey = null
            }
        };

        return movement;
    }

    private decimal GenerateRealisticAmount()
    {
        // Generate amounts with realistic distribution
        // 60% small amounts (0.01 - 100)
        // 30% medium amounts (100 - 10000)
        // 10% large amounts (10000 - 100000)
        var tier = _random.NextDouble();
        
        double amount = tier switch
        {
            < 0.6 => _random.NextDouble() * 100 + 0.01,
            < 0.9 => _random.NextDouble() * 9900 + 100,
            _ => _random.NextDouble() * 90000 + 10000
        };

        return Math.Round((decimal)amount, 8);
    }

    /// <summary>
    /// Gets the external key prefix for this run (used for cleanup).
    /// </summary>
    public string GetExternalKeyPrefix() => $"B-{_runId}-";
}
