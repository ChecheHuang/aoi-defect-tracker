using AoiTracker.Api.Alerts;
using AoiTracker.Domain;
using AoiTracker.Domain.Alerts;
using AoiTracker.Domain.Csv;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Imports;

public sealed record ImportResult(int BatchId, string FileName, int TotalRows, int Accepted, int Duplicates, IReadOnlyList<RowError> Errors);

/// <summary>這次匯入從哪裡來。自動匯入要帶檔案內容的雜湊，重啟後才認得出「已經完整匯入過」。</summary>
public sealed record ImportOrigin
{
    public BatchSource Source { get; }
    public string? FileSha256 { get; }

    private ImportOrigin(BatchSource source, string? fileSha256)
    {
        Source = source;
        FileSha256 = fileSha256;
    }

    public static ImportOrigin Upload { get; } = new(source: BatchSource.Upload, fileSha256: null);

    public static ImportOrigin Inbox(string fileSha256) =>
        string.IsNullOrWhiteSpace(fileSha256)
            ? throw new ArgumentException("自動匯入必須帶檔案雜湊", nameof(fileSha256))
            : new(source: BatchSource.Inbox, fileSha256: fileSha256);
}

/// <summary>要寫入的列在檢查之後、寫入之前被別的匯入搶先寫進去了。</summary>
public sealed class ImportConflictException() : Exception("這批資料剛被其他人匯入，請重新上傳，已存在的列會自動略過");

public sealed class CsvImporter(AoiDbContext db, YieldAlertService alerts, TimeProvider clock)
{
    public async Task<ImportResult> ImportAsync(string fileName, string content, ImportOrigin origin, CancellationToken ct)
    {
        var machineIds = await db.Machines.ToDictionaryAsync(m => m.Code, m => m.Id, ct);
        var outcome = InspectionCsv.Parse(content, machineIds.Keys.ToHashSet());

        // 同一個檔案裡重複的列只留第一筆
        var uniqueInFile = outcome.Rows
            .DistinctBy(r => (r.MachineCode, r.PanelSerial, r.InspectedAtUtc))
            .ToList();

        var existingKeys = await ExistingKeysAsync(rows: uniqueInFile, machineIds: machineIds, ct: ct);
        // 依唯一鍵排序後再寫入：兩份內容重疊、但列順序不同的檔案同時匯入時，
        // 大家用同樣的順序去搶同一批鍵，才不會互相等對方手上的鎖而死結
        var newRows = uniqueInFile
            .Where(r => !existingKeys.Contains((machineIds[r.MachineCode], r.PanelSerial, r.InspectedAtUtc)))
            .OrderBy(r => r.PanelSerial, StringComparer.Ordinal)
            .ThenBy(r => r.InspectedAtUtc)
            .ThenBy(r => machineIds[r.MachineCode])
            .ToList();

        var batch = new InspectionBatch
        {
            FileName = Path.GetFileName(fileName),
            ImportedAtUtc = clock.GetUtcNow().UtcDateTime,
            TotalRows = outcome.TotalRows,
            AcceptedRows = newRows.Count,
            Source = origin.Source,
            // 只有每一列都沒錯的檔案才記雜湊（「這份已經完整匯入」）。有錯誤列的檔案不記：修好設定（例如新增機台）
            // 之後把同一份檔案再丟一次要能補進去，已經匯入的列本來就會被去重略過，重丟是安全的
            SourceFileSha256 = outcome.Errors.Count == 0 ? origin.FileSha256 : null,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            db.Batches.Add(batch);
            await db.SaveChangesAsync(ct);
            db.Results.AddRange(newRows.Select(r => ToEntity(row: r, batchId: batch.Id, machineId: machineIds[r.MachineCode])));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 「先查有沒有、再寫入」之間沒有鎖，兩份內容重疊的檔案同時匯入時，後寫的那份會被唯一索引擋下。
            // 各家資料庫的錯誤碼不同，所以不看錯誤碼，改成回頭再查一次：真的已經有人寫入才算衝突
            // 請求被取消時也要把交易收乾淨，所以回滾不跟著取消
            await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            var takenMeanwhile = await ExistingKeysAsync(rows: newRows, machineIds: machineIds, ct: ct);
            if (!newRows.Any(r => takenMeanwhile.Contains((machineIds[r.MachineCode], r.PanelSerial, r.InspectedAtUtc)))) throw;
            throw new ImportConflictException();
        }

        // 交易已經提交才評估告警：網頁上傳與收件夾自動匯入都走這裡。評估失敗不會讓匯入失敗
        await alerts.EvaluateAfterChangeAsync(
            targets: newRows.Select(r => YieldAlertRules.DayOf(machineCode: r.MachineCode, inspectedAtUtc: r.InspectedAtUtc)).Distinct().ToList(),
            ct: ct);

        return new ImportResult(
            BatchId: batch.Id,
            FileName: batch.FileName,
            TotalRows: outcome.TotalRows,
            Accepted: newRows.Count,
            Duplicates: outcome.Rows.Count - newRows.Count,
            Errors: outcome.Errors);
    }

    private async Task<HashSet<(int MachineId, string PanelSerial, DateTime InspectedAtUtc)>> ExistingKeysAsync(
        IReadOnlyList<InspectionRow> rows, IReadOnlyDictionary<string, int> machineIds, CancellationToken ct)
    {
        if (rows.Count == 0) return [];

        var serials = rows.Select(r => r.PanelSerial).Distinct().ToList();
        var existing = new List<(int, string, DateTime)>();
        // Oracle 的 IN 最多 1000 個值
        foreach (var chunk in serials.Chunk(1000))
        {
            var found = await db.Results
                .Where(r => chunk.Contains(r.PanelSerial))
                .Select(r => new { r.MachineId, r.PanelSerial, r.InspectedAtUtc })
                .ToListAsync(ct);
            existing.AddRange(found.Select(f => (f.MachineId, f.PanelSerial, f.InspectedAtUtc)));
        }
        return existing.ToHashSet();
    }

    private static InspectionResult ToEntity(InspectionRow row, int batchId, int machineId) => new()
    {
        BatchId = batchId,
        MachineId = machineId,
        PanelSerial = row.PanelSerial,
        InspectedAtUtc = row.InspectedAtUtc,
        AoiVerdict = row.Verdict,
        DefectType = row.DefectType,
        ReviewStatus = row.Verdict == AoiVerdict.Ng ? ReviewStatus.Pending : ReviewStatus.NotRequired,
    };
}
