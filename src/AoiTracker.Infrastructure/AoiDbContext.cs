using AoiTracker.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AoiTracker.Infrastructure;

public class AoiDbContext(DbContextOptions<AoiDbContext> options) : DbContext(options)
{
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<InspectionBatch> Batches => Set<InspectionBatch>();
    public DbSet<InspectionResult> Results => Set<InspectionResult>();

    // Oracle TIMESTAMP、SQL Server datetime2 讀回來 Kind 是 Unspecified，JSON 會少掉結尾的 Z
    private static readonly ValueConverter<DateTime, DateTime> UtcConverter =
        new(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private static readonly ValueConverter<DateTime?, DateTime?> NullableUtcConverter =
        new(v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Machine>(e =>
        {
            e.ToTable("MACHINES");
            e.Property(m => m.Code).HasMaxLength(20);
            e.Property(m => m.Line).HasMaxLength(20);
            e.HasIndex(m => m.Code).IsUnique();
            e.HasData(
                new Machine { Id = 1, Code = "AOI-01", Line = "L1" },
                new Machine { Id = 2, Code = "AOI-02", Line = "L1" },
                new Machine { Id = 3, Code = "AOI-03", Line = "L2" });
        });

        modelBuilder.Entity<InspectionBatch>(e =>
        {
            e.ToTable("INSPECTION_BATCHES");
            e.Property(b => b.FileName).HasMaxLength(260);
            e.Property(b => b.ImportedAtUtc).HasConversion(UtcConverter);
        });

        modelBuilder.Entity<InspectionResult>(e =>
        {
            e.ToTable("INSPECTION_RESULTS");
            e.Property(r => r.PanelSerial).HasMaxLength(30);
            e.Property(r => r.InspectedAtUtc).HasConversion(UtcConverter);
            e.Property(r => r.ReviewedAtUtc).HasConversion(NullableUtcConverter);
            // 存字串，直接查表比較好讀
            e.Property(r => r.AoiVerdict).HasConversion<string>().HasMaxLength(10);
            e.Property(r => r.DefectType).HasConversion<string>().HasMaxLength(20);
            // 併發控制：UPDATE 會帶上 WHERE REVIEW_STATUS = 讀出來時的值。
            // 兩個人同時複判同一片時，後送出的那位更新不到任何列，EF 會丟 DbUpdateConcurrencyException
            e.Property(r => r.ReviewStatus).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            e.Property(r => r.ReviewedBy).HasMaxLength(50);
            e.Property(r => r.ReviewNote).HasMaxLength(500);

            e.HasOne(r => r.Machine).WithMany().HasForeignKey(r => r.MachineId);
            e.HasOne<InspectionBatch>().WithMany().HasForeignKey(r => r.BatchId);

            // 擋重複匯入
            e.HasIndex(r => new { r.PanelSerial, r.InspectedAtUtc, r.MachineId }).IsUnique();
            e.HasIndex(r => r.InspectedAtUtc);
            e.HasIndex(r => r.ReviewStatus);
        });
    }
}
