using AoiTracker.Domain;
using AoiTracker.Domain.Csv;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Imports;

public sealed record ImportResult(int BatchId, string FileName, int TotalRows, int Accepted, int Duplicates, IReadOnlyList<RowError> Errors);

/// <summary>
/// 匯入流程的 I/O 外殼：讀資料庫、寫資料庫。
/// 解析與驗證交給純函式 InspectionCsv.Parse，這裡只負責查重複與存檔。
/// </summary>
public sealed class CsvImporter(AoiDbContext db, TimeProvider clock)
{
    public async Task<ImportResult> ImportAsync(string fileName, string content, CancellationToken ct)
    {
        var machineIds = await db.Machines.ToDictionaryAsync(m => m.Code, m => m.Id, ct);
        var outcome = InspectionCsv.Parse(content, machineIds.Keys.ToHashSet());

        // 檔案內自己重複的列只留第一筆
        var uniqueInFile = outcome.Rows
            .DistinctBy(r => (r.MachineCode, r.PanelSerial, r.InspectedAtUtc))
            .ToList();

        var existingKeys = await ExistingKeysAsync(rows: uniqueInFile, machineIds: machineIds, ct: ct);
        var newRows = uniqueInFile
            .Where(r => !existingKeys.Contains((machineIds[r.MachineCode], r.PanelSerial, r.InspectedAtUtc)))
            .ToList();

        var batch = new InspectionBatch
        {
            FileName = Path.GetFileName(fileName),
            ImportedAtUtc = clock.GetUtcNow().UtcDateTime,
            TotalRows = outcome.TotalRows,
            AcceptedRows = newRows.Count,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Batches.Add(batch);
        await db.SaveChangesAsync(ct);
        db.Results.AddRange(newRows.Select(r => ToEntity(row: r, batchId: batch.Id, machineId: machineIds[r.MachineCode])));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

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
        // Oracle 的 IN 清單上限 1000 筆，分批查詢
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
