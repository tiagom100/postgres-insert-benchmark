namespace PostgresInsertBenchmark.Entities;

/// <summary>
/// Represents a financial movement record.
/// Maps to public.movement table with IDENTITY primary key.
/// </summary>
public class Movement
{
    public long Id { get; set; }
    public long AcquirerId { get; set; }
    public string ProviderKey { get; set; } = null!;
    public long MerchantSubsetId { get; set; }
    public short MovementCategoryId { get; set; }
    public string? SourceKey { get; set; }
    public string ExternalKey { get; set; } = null!;
    public short FinancialSchemeId { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset AccrualDate { get; set; }
    public DateOnly? OriginalDueDate { get; set; }
    public DateOnly DueDate { get; set; }
    public short? ScheduleItemNumber { get; set; }
    public short Currency { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Navigation property to the mutable counterpart (1:1 relationship).
    /// </summary>
    public MovementMutable? Mutable { get; set; }
}
