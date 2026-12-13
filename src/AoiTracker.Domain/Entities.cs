namespace AoiTracker.Domain;

public class Machine
{
    public int Id { get; set; }
    public required string Code { get; set; }
    public required string Line { get; set; }
}

public class InspectionBatch
{
    public int Id { get; set; }
    public required string FileName { get; set; }
    public DateTime ImportedAtUtc { get; set; }
    public int TotalRows { get; set; }
    public int AcceptedRows { get; set; }
}

public class InspectionResult
{
    public long Id { get; set; }
    public int BatchId { get; set; }
    public int MachineId { get; set; }
    public Machine? Machine { get; set; }
    public required string PanelSerial { get; set; }
    public DateTime InspectedAtUtc { get; set; }
    public AoiVerdict AoiVerdict { get; set; }
    public DefectType? DefectType { get; set; }
    public ReviewStatus ReviewStatus { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public string? ReviewNote { get; set; }

    /// <summary>
    /// 套用人工複判。複判規則集中在這裡，Controller 不必自己檢查。
    /// MVP 只保留最後一次複判，但只允許對「待複判」的 NG 片操作，避免誤改已結案的紀錄。
    /// </summary>
    public void ApplyReview(ReviewDecision decision)
    {
        if (ReviewStatus != ReviewStatus.Pending)
            throw new DomainException($"只有待複判的 NG 片可以複判，目前狀態為 {ReviewStatus}");

        ReviewStatus = decision.Status;
        ReviewedBy = decision.ReviewedBy;
        ReviewedAtUtc = decision.ReviewedAtUtc;
        ReviewNote = decision.Note;
    }
}

/// <summary>一次複判的內容；建立時就驗證，之後使用不必再檢查。</summary>
public sealed record ReviewDecision
{
    public ReviewStatus Status { get; }
    public string ReviewedBy { get; }
    public DateTime ReviewedAtUtc { get; }
    public string? Note { get; }

    private ReviewDecision(ReviewStatus status, string reviewedBy, DateTime reviewedAtUtc, string? note)
    {
        Status = status;
        ReviewedBy = reviewedBy;
        ReviewedAtUtc = reviewedAtUtc;
        Note = note;
    }

    public static ReviewDecision Create(ReviewStatus status, string reviewedBy, DateTime reviewedAtUtc, string? note)
    {
        if (status is not (ReviewStatus.ConfirmedDefect or ReviewStatus.FalseCall))
            throw new DomainException("複判結果只能是 ConfirmedDefect 或 FalseCall");
        if (string.IsNullOrWhiteSpace(reviewedBy))
            throw new DomainException("複判人員必填");
        if (reviewedAtUtc.Kind != DateTimeKind.Utc)
            throw new DomainException("複判時間必須是 UTC");

        return new ReviewDecision(status, reviewedBy.Trim(), reviewedAtUtc, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
    }
}

public class DomainException(string message) : Exception(message);
