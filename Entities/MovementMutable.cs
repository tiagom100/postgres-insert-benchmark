namespace PostgresInsertBenchmark.Entities;

/// <summary>
/// Represents the mutable part of a movement record.
/// Maps to public.movement_mutable table with shared PK (1:1 with Movement).
/// </summary>
public class MovementMutable
{
    /// <summary>
    /// Same value as Movement.Id (shared PK, not auto-generated).
    /// </summary>
    public long Id { get; set; }
    
    public long MerchantSubsetId { get; set; }
    public DateOnly DueDate { get; set; }
    public Guid? BalanceKey { get; set; }

    /// <summary>
    /// Navigation property to the parent movement (1:1 relationship).
    /// </summary>
    public Movement? Movement { get; set; }
}
