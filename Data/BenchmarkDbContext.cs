using Microsoft.EntityFrameworkCore;
using PostgresInsertBenchmark.Entities;

namespace PostgresInsertBenchmark.Data;

/// <summary>
/// EF Core DbContext for benchmark operations.
/// Configures 1:1 relationship between Movement and MovementMutable with shared PK.
/// </summary>
public class BenchmarkDbContext(DbContextOptions<BenchmarkDbContext> options) : DbContext(options)
{
    public DbSet<Movement> Movements => Set<Movement>();
    public DbSet<MovementMutable> MovementMutables => Set<MovementMutable>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Movement configuration
        modelBuilder.Entity<Movement>(entity =>
        {
            entity.ToTable("movement", "public");
            
            entity.HasKey(e => e.Id);
            
            // Id is GENERATED ALWAYS AS IDENTITY - use Npgsql's UseIdentityAlwaysColumn
            entity.Property(e => e.Id)
                .HasColumnName("id")
                .UseIdentityAlwaysColumn();
            
            entity.Property(e => e.AcquirerId)
                .HasColumnName("acquirer_id")
                .IsRequired();
            
            entity.Property(e => e.ProviderKey)
                .HasColumnName("provider_key")
                .HasMaxLength(32)
                .IsRequired();
            
            entity.Property(e => e.MerchantSubsetId)
                .HasColumnName("merchant_subset_id")
                .IsRequired();
            
            entity.Property(e => e.MovementCategoryId)
                .HasColumnName("movement_category_id")
                .IsRequired();
            
            entity.Property(e => e.SourceKey)
                .HasColumnName("source_key")
                .HasMaxLength(32);
            
            entity.Property(e => e.ExternalKey)
                .HasColumnName("external_key")
                .HasMaxLength(32)
                .IsRequired();
            
            entity.Property(e => e.FinancialSchemeId)
                .HasColumnName("financial_scheme_id")
                .IsRequired();
            
            entity.Property(e => e.Amount)
                .HasColumnName("amount")
                .HasPrecision(24, 8)
                .IsRequired();
            
            entity.Property(e => e.AccrualDate)
                .HasColumnName("accrual_date")
                .IsRequired();
            
            entity.Property(e => e.OriginalDueDate)
                .HasColumnName("original_due_date");
            
            entity.Property(e => e.DueDate)
                .HasColumnName("due_date")
                .IsRequired();
            
            entity.Property(e => e.ScheduleItemNumber)
                .HasColumnName("schedule_item_number");
            
            entity.Property(e => e.Currency)
                .HasColumnName("currency")
                .IsRequired();
            
            entity.Property(e => e.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .IsRequired();

            // 1:1 relationship with MovementMutable
            entity.HasOne(e => e.Mutable)
                .WithOne(m => m.Movement)
                .HasForeignKey<MovementMutable>(m => m.Id)
                .IsRequired(false);

            // Unique index
            entity.HasIndex(e => new { e.ExternalKey, e.AccrualDate, e.MovementCategoryId, e.ScheduleItemNumber })
                .IsUnique()
                .HasDatabaseName("uk_movement_externalkey_accrualdate_movementcategory_scheduleitemnumber");
        });

        // MovementMutable configuration
        modelBuilder.Entity<MovementMutable>(entity =>
        {
            entity.ToTable("movement_mutable", "public");
            
            entity.HasKey(e => e.Id);
            
            // Id is NOT auto-generated - it shares PK with Movement
            entity.Property(e => e.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            
            entity.Property(e => e.MerchantSubsetId)
                .HasColumnName("merchant_subset_id")
                .IsRequired();
            
            entity.Property(e => e.DueDate)
                .HasColumnName("due_date")
                .IsRequired();
            
            entity.Property(e => e.BalanceKey)
                .HasColumnName("balance_key");
        });
    }
}
