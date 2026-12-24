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
    public BatchSource Source { get; set; }
    /// <summary>
    /// 自動匯入、而且每一列都沒錯的檔案內容雜湊（手動上傳、或有錯誤列的是 null）。唯一：程序在「寫進資料庫」
    /// 與「把檔案搬走」之間中斷的話，重啟後同一個檔案還在收件夾裡，靠它認出「已經完整匯入過」，不再多一筆匯入紀錄。
    /// 有錯誤列的不記，修好原因後同一份檔案再丟一次才補得進去。
    /// </summary>
    public string? SourceFileSha256 { get; set; }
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

    // 這一列只留「目前」的複判結果，查詢與報表不必再去算歷史；
    // 每一次複判（含改判）另外回傳一筆 ReviewEvent，由呼叫端在同一個交易裡存進歷史表
    public ReviewEvent ApplyReview(ReviewDecision decision)
    {
        // 可以改判之後，「只有待複判才能判」這道關卡不在了：複判的人按下去時畫面上看到的狀態，
        // 可能已經被別人改掉。不檢查的話，後送出的人會在不知情的情況下蓋掉前一個人的判斷
        if (ReviewStatus != decision.SeenStatus)
            throw new StaleReviewException();
        if (ReviewStatus == ReviewStatus.NotRequired)
            throw new DomainException("AOI 判定 OK 的面板不需要複判");
        if (ReviewStatus == decision.Status)
            throw new DomainException("複判結果與目前相同");
        // 第一次複判可以不寫備註；推翻別人或自己先前的判斷要說明原因，之後追查才看得懂
        if (ReviewStatus != ReviewStatus.Pending && decision.Note is null)
            throw new DomainException("改判必須填寫理由");

        var reviewEvent = new ReviewEvent
        {
            ResultId = Id,
            FromStatus = ReviewStatus,
            ToStatus = decision.Status,
            ReviewedBy = decision.ReviewedBy,
            ReviewedAtUtc = decision.ReviewedAtUtc,
            Note = decision.Note,
        };

        ReviewStatus = decision.Status;
        ReviewedBy = decision.ReviewedBy;
        ReviewedAtUtc = decision.ReviewedAtUtc;
        ReviewNote = decision.Note;
        return reviewEvent;
    }
}

// 複判歷史：只新增、不修改也不刪除，所以屬性都是 init
public class ReviewEvent
{
    public long Id { get; init; }
    public long ResultId { get; init; }
    public ReviewStatus FromStatus { get; init; }
    public ReviewStatus ToStatus { get; init; }
    public required string ReviewedBy { get; init; }
    public DateTime ReviewedAtUtc { get; init; }
    public string? Note { get; init; }
}

public class AppUser
{
    public int Id { get; set; }
    public required string Username { get; set; }
    public required string DisplayName { get; set; }
    /// <summary>用 Microsoft 帳號登入的使用者沒有密碼（null），不能用帳號密碼登入。</summary>
    public string? PasswordHash { get; set; }
    public UserRole Role { get; set; }
    /// <summary>外部身分提供者（<c>Entra</c>）；本系統自己的帳號是 null。</summary>
    public string? ExternalProvider { get; set; }
    /// <summary>外部身分的租用戶 ID（Entra 的 tid）。</summary>
    public string? ExternalTenantId { get; set; }
    /// <summary>外部身分在租用戶裡不變的 ID（Entra 的 oid）。三個欄位一起唯一。</summary>
    public string? ExternalSubject { get; set; }
}

public sealed record ReviewDecision
{
    public ReviewStatus Status { get; }
    public ReviewStatus SeenStatus { get; }
    public string ReviewedBy { get; }
    public DateTime ReviewedAtUtc { get; }
    public string? Note { get; }

    public const int MaxNoteLength = 500;

    private ReviewDecision(ReviewStatus status, ReviewStatus seenStatus, string reviewedBy, DateTime reviewedAtUtc, string? note)
    {
        Status = status;
        SeenStatus = seenStatus;
        ReviewedBy = reviewedBy;
        ReviewedAtUtc = reviewedAtUtc;
        Note = note;
    }

    /// <param name="seenStatus">複判的人送出時，畫面上看到的複判狀態。</param>
    public static ReviewDecision Create(ReviewStatus status, ReviewStatus seenStatus, string reviewedBy, DateTime reviewedAtUtc, string? note)
    {
        if (status is not (ReviewStatus.ConfirmedDefect or ReviewStatus.FalseCall))
            throw new DomainException("複判結果只能是 ConfirmedDefect 或 FalseCall");
        if (string.IsNullOrWhiteSpace(reviewedBy))
            throw new DomainException("複判人員必填");
        if (reviewedAtUtc.Kind != DateTimeKind.Utc)
            throw new DomainException("複判時間必須是 UTC");

        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        // 資料庫欄位只有這麼長；在這裡擋下來回 400，不要等到寫入才變成 500
        if (trimmedNote?.Length > MaxNoteLength)
            throw new DomainException($"備註最多 {MaxNoteLength} 個字");

        return new ReviewDecision(status, seenStatus, reviewedBy.Trim(), reviewedAtUtc, trimmedNote);
    }
}

public class DomainException(string message) : Exception(message);

/// <summary>複判的人看到的狀態已經不是最新的。</summary>
public class StaleReviewException() : Exception("這片面板剛被其他人複判過，請重新查詢");
