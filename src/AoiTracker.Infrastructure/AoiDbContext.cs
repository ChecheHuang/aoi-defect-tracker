using AoiTracker.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AoiTracker.Infrastructure;

public class AoiDbContext(DbContextOptions<AoiDbContext> options) : DbContext(options)
{
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<InspectionBatch> Batches => Set<InspectionBatch>();
    public DbSet<InspectionResult> Results => Set<InspectionResult>();

    // Oracle 的 TIMESTAMP 不記錄時區，讀回來 Kind 會是 Unspecified；
    // 資料庫一律存 UTC（spec §9），所以讀取時補回 Kind=Utc，避免序列化成沒有 Z 的時間。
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
            // 列舉存成字串，直接查資料庫也看得懂
            e.Property(r => r.AoiVerdict).HasConversion<string>().HasMaxLength(10);
            e.Property(r => r.DefectType).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.ReviewStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.ReviewedBy).HasMaxLength(50);
            e.Property(r => r.ReviewNote).HasMaxLength(500);

            e.HasOne(r => r.Machine).WithMany().HasForeignKey(r => r.MachineId);
            e.HasOne<InspectionBatch>().WithMany().HasForeignKey(r => r.BatchId);

            // 同一機台同一時間同一片只能有一筆，防止重複匯入（spec §3）
            e.HasIndex(r => new { r.PanelSerial, r.InspectedAtUtc, r.MachineId }).IsUnique();
            e.HasIndex(r => r.InspectedAtUtc);
            e.HasIndex(r => r.ReviewStatus);
        });
    }
}
