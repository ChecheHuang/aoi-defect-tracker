using AoiTracker.Domain;
using AoiTracker.Domain.Alerts;
using AoiTracker.Domain.Images;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AoiTracker.Infrastructure;

public class AoiDbContext(DbContextOptions<AoiDbContext> options) : DbContext(options)
{
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<InspectionBatch> Batches => Set<InspectionBatch>();
    public DbSet<InspectionResult> Results => Set<InspectionResult>();
    public DbSet<ReviewEvent> ReviewEvents => Set<ReviewEvent>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<DefectImage> DefectImages => Set<DefectImage>();
    public DbSet<YieldAlert> YieldAlerts => Set<YieldAlert>();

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
            e.Property(b => b.Source).HasConversion<string>().HasMaxLength(10);
            e.Property(b => b.SourceFileSha256).HasMaxLength(64);
            // 同一個檔案只自動匯入一次（手動上傳是 null，不受限制）
            e.HasIndex(b => b.SourceFileSha256).IsUnique();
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
            // 併發控制：UPDATE 會帶上 WHERE "ReviewStatus" = 讀出來時的值。
            // 兩個人同時複判同一片時，後送出的那位更新不到任何列，EF 會丟 DbUpdateConcurrencyException
            e.Property(r => r.ReviewStatus).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            e.Property(r => r.ReviewedBy).HasMaxLength(50);
            e.Property(r => r.ReviewNote).HasMaxLength(ReviewDecision.MaxNoteLength);

            e.HasOne(r => r.Machine).WithMany().HasForeignKey(r => r.MachineId);
            e.HasOne<InspectionBatch>().WithMany().HasForeignKey(r => r.BatchId);

            // 擋重複匯入
            e.HasIndex(r => new { r.PanelSerial, r.InspectedAtUtc, r.MachineId }).IsUnique();
            // 以下兩個索引的依據與量測數字見 docs/design.md〈資料庫效能〉。
            // 時間範圍查詢：開頭的（時間, Id）跟清單的排序一致，分頁取到第 N 筆就停；
            // 後面帶著報表 GROUP BY 與清單篩選用到的欄位（covering），報表只讀索引、不回資料表。
            // 原本單獨的時間索引能做的它都能做，所以拿掉那個
            e.HasIndex(r => new { r.InspectedAtUtc, r.Id, r.MachineId, r.AoiVerdict, r.DefectType, r.ReviewStatus })
                .HasDatabaseName("IX_INSPECTION_RESULTS_TimeRange");
            // 清單預設畫面「NG、待複判、依時間新到舊」：篩選與排序都在索引裡，筆數只數索引、分頁讀 50 筆就停。
            // 取代原本只有 ReviewStatus 的索引
            e.HasIndex(r => new { r.ReviewStatus, r.AoiVerdict, r.InspectedAtUtc, r.Id })
                .HasDatabaseName("IX_INSPECTION_RESULTS_ReviewQueue");
        });

        modelBuilder.Entity<ReviewEvent>(e =>
        {
            e.ToTable("REVIEW_EVENTS");
            e.Property(v => v.FromStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(v => v.ToStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(v => v.ReviewedBy).HasMaxLength(50);
            e.Property(v => v.ReviewedAtUtc).HasConversion(UtcConverter);
            e.Property(v => v.Note).HasMaxLength(ReviewDecision.MaxNoteLength);
            e.HasOne<InspectionResult>().WithMany().HasForeignKey(v => v.ResultId);
        });

        modelBuilder.Entity<DefectImage>(e =>
        {
            e.ToTable("DEFECT_IMAGES");
            e.Property(i => i.StorageKey).HasMaxLength(100);
            e.Property(i => i.ContentType).HasMaxLength(50);
            e.Property(i => i.Sha256).HasMaxLength(64);
            e.Property(i => i.UploadedBy).HasMaxLength(50);
            e.Property(i => i.UploadedAtUtc).HasConversion(UtcConverter);
            // 併發控制：開始初判與寫回結果的 UPDATE 都帶上 WHERE "AiStatus" = … AND "AiRequestedAtUtc" = 讀出來時的值。
            // 兩個人同時按「重新初判」只有一個寫得進去；已經被別人接手的那次，結果也寫不回去
            e.Property(i => i.AiStatus).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            e.Property(i => i.AiRequestedAtUtc).HasConversion(NullableUtcConverter).IsConcurrencyToken();
            e.Property(i => i.AiVerdict).HasConversion<string>().HasMaxLength(20);
            e.Property(i => i.AiDefectType).HasConversion<string>().HasMaxLength(20);
            e.Property(i => i.AiReason).HasMaxLength(AiSuggestion.MaxReasonLength);
            e.Property(i => i.AiModel).HasMaxLength(50);
            e.Property(i => i.AiError).HasMaxLength(DefectImage.MaxErrorLength);
            e.Property(i => i.AiAssessedAtUtc).HasConversion(NullableUtcConverter);
            e.HasOne<InspectionResult>().WithMany().HasForeignKey(i => i.ResultId);

            e.HasIndex(i => i.StorageKey).IsUnique();
            // 同一片面板不重複存同一張圖；也是「列出這片面板的影像」用的索引
            e.HasIndex(i => new { i.ResultId, i.Sha256 }).IsUnique();
            // AI 初判 worker 每幾秒查一次「排隊中、或處理中卡太久」的影像，依時間先進先出
            e.HasIndex(i => new { i.AiStatus, i.AiRequestedAtUtc }).HasDatabaseName("IX_DEFECT_IMAGES_AiQueue");
        });

        modelBuilder.Entity<YieldAlert>(e =>
        {
            e.ToTable("YIELD_ALERTS");
            e.Property(a => a.Rule).HasConversion<string>().HasMaxLength(30);
            e.Property(a => a.MachineCode).HasMaxLength(20);
            e.Property(a => a.Message).HasMaxLength(YieldAlert.MaxMessageLength);
            e.Property(a => a.CreatedAtUtc).HasConversion(UtcConverter);
            e.Property(a => a.DeliveryStatus).HasConversion<string>().HasMaxLength(20);
            // 併發控制：取走送出與寫回結果的 UPDATE 都帶上 WHERE "Attempts" = 讀出來時的值，同一則不會被兩個 worker 送兩次
            e.Property(a => a.Attempts).IsConcurrencyToken();
            e.Property(a => a.NextAttemptAtUtc).HasConversion(UtcConverter);
            e.Property(a => a.LastError).HasMaxLength(YieldAlert.MaxErrorLength);
            e.Property(a => a.DeliveredAtUtc).HasConversion(NullableUtcConverter);
            // 同一個事件（規則、機台、日期）只記一次、只通知一次；兩個匯入同時判斷出同一個事件，後寫的被擋下
            e.HasIndex(a => new { a.Rule, a.MachineCode, a.TaiwanDate }).IsUnique();
            // 送出 worker 找「還沒送、時間到了」的
            e.HasIndex(a => new { a.DeliveryStatus, a.NextAttemptAtUtc }).HasDatabaseName("IX_YIELD_ALERTS_Outbox");
            e.HasIndex(a => a.CreatedAtUtc);
        });

        modelBuilder.Entity<AppUser>(e =>
        {
            e.ToTable("APP_USERS");
            e.Property(u => u.Username).HasMaxLength(50);
            e.Property(u => u.DisplayName).HasMaxLength(50);
            e.Property(u => u.PasswordHash).HasMaxLength(200);
            e.Property(u => u.Role).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(u => u.Username).IsUnique();
            e.Property(u => u.ExternalProvider).HasMaxLength(20);
            e.Property(u => u.ExternalTenantId).HasMaxLength(36);
            e.Property(u => u.ExternalSubject).HasMaxLength(36);
            // 同一個外部身分只對應一個帳號；第一次登入兩個請求同時建帳號時，後寫的被擋下
            e.HasIndex(u => new { u.ExternalProvider, u.ExternalTenantId, u.ExternalSubject }).IsUnique()
                .HasDatabaseName("IX_APP_USERS_External");
            // 示範帳號，密碼是 demo-帳號（README 有寫）。雜湊是 ASP.NET Core Identity 的 PasswordHasher 產生的，
            // 寫死在這裡是因為 HasData 的內容必須每次都相同，不然每次都會產生新的 migration
            e.HasData(
                new AppUser { Id = 1, Username = "viewer", DisplayName = "檢視者", Role = UserRole.Viewer, PasswordHash = "AQAAAAIAAYagAAAAEP5en8ar8ATz/3cOeBNpu3UUYIfskxYfXYWnbjTcbJY890z69dL5iQqVes+gJDcCyw==" },
                new AppUser { Id = 2, Username = "qa", DisplayName = "品管一", Role = UserRole.Qa, PasswordHash = "AQAAAAIAAYagAAAAECU7UrdkuzwMeiCP2iBRX4AG1wLLyN5VDDHF9gfG+xbopKetaXuS9+QH0ZmxpNCJKA==" },
                new AppUser { Id = 3, Username = "qa2", DisplayName = "品管二", Role = UserRole.Qa, PasswordHash = "AQAAAAIAAYagAAAAEBvnKJct4JrjgoUDyphftpd2AftnUf3p9HJTS8daGqH3OGHASWZT7NgNs59VksOoog==" });
        });
    }
}
