namespace AoiTracker.Domain.Images;

public enum AiAssessmentStatus
{
    /// <summary>沒有設定視覺模型的金鑰：影像照樣能存、能看，只是沒有建議。</summary>
    NotConfigured,
    /// <summary>排隊中：等背景 worker 取走。狀態存在資料庫，程序重啟後 worker 會接著處理。</summary>
    Queued,
    /// <summary>worker 已取走、正在等模型；超過 <see cref="DefectImage.StaleAfter"/> 還沒結果，視為處理到一半中斷，可以接手。</summary>
    Processing,
    Succeeded,
    Failed,
}

/// <summary>
/// 一張 NG 面板的瑕疵影像。影像檔本身放在檔案儲存（<c>StorageKey</c>），資料庫只存中繼資料與 AI 初判。
/// 影像的中繼資料建立後不再改；會變的只有 AI 初判那幾欄。
/// </summary>
public class DefectImage
{
    public long Id { get; init; }
    public long ResultId { get; init; }
    /// <summary>儲存位置的鍵，由系統產生（年/月/隨機 GUID），跟使用者上傳時的檔名無關。</summary>
    public required string StorageKey { get; init; }
    public required string ContentType { get; init; }
    public long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required string UploadedBy { get; init; }
    public DateTime UploadedAtUtc { get; init; }

    // AI 初判只是建議，不會動到 InspectionResult 的複判狀態
    public AiAssessmentStatus AiStatus { get; private set; }
    public ReviewStatus? AiVerdict { get; private set; }
    public DefectType? AiDefectType { get; private set; }
    public double? AiConfidence { get; private set; }
    public string? AiReason { get; private set; }
    public string? AiModel { get; private set; }
    public string? AiError { get; private set; }
    public DateTime? AiAssessedAtUtc { get; private set; }
    /// <summary>
    /// 這一次初判的時間點：排隊中是進佇列的時間，處理中是 worker 取走的時間。跟 AiStatus 一起當併發權杖：
    /// 取走、重新排隊與寫回結果都帶著它當條件，兩個 worker（或 worker 與按「重新初判」的人）同時動手只有一個搶得到；
    /// 搶輸的、或已經被別人接手的那次，結果寫不回去，不會互蓋。
    /// </summary>
    public DateTime? AiRequestedAtUtc { get; private set; }
    /// <summary>
    /// 這一輪排隊以來被 worker 取走幾次。正常一次就有結果；一直被接手代表每次都在半路中斷
    /// （程序重啟、寫回資料庫失敗），到 <see cref="MaxProcessingAttempts"/> 就記成失敗，不再無限重來、燒模型的額度。
    /// </summary>
    public int AiAttempts { get; private set; }

    public const int MaxErrorLength = 500;
    public const int MaxProcessingAttempts = 3;

    /// <summary>
    /// 處理中超過這麼久還沒結果，就當成中斷（例如程序在等模型時重啟），worker 會自動接手，人也可以按重新初判。
    /// 是視覺模型逾時（30 秒）的兩倍：正常的呼叫一定在這之前結束。
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 只有 AOI 判 NG 的面板才需要瑕疵影像。建立時就排進 AI 初判的佇列；沒設定模型的話，
    /// 呼叫端接著呼叫 <see cref="RecordNotConfigured"/>。
    /// </summary>
    public static DefectImage Create(InspectionResult result, ImageFile file, string storageKey, string uploadedBy, DateTime uploadedAtUtc)
    {
        if (result.AoiVerdict != AoiVerdict.Ng)
            throw new DomainException("只有 AOI 判定 NG 的面板可以上傳瑕疵影像");
        if (string.IsNullOrWhiteSpace(uploadedBy)) throw new DomainException("上傳者必填");
        if (uploadedAtUtc.Kind != DateTimeKind.Utc) throw new DomainException("上傳時間必須是 UTC");

        return new DefectImage
        {
            ResultId = result.Id,
            StorageKey = storageKey,
            ContentType = file.ContentType,
            SizeBytes = file.SizeBytes,
            Sha256 = file.Sha256,
            UploadedBy = uploadedBy.Trim(),
            UploadedAtUtc = uploadedAtUtc,
            AiStatus = AiAssessmentStatus.Queued,
            AiRequestedAtUtc = uploadedAtUtc,
        };
    }

    /// <summary>
    /// 儲存鍵：<c>yyyy/MM/{guid}.png</c>。只由系統產生的值組成，沒有任何使用者輸入，
    /// 所以不會出現 <c>../</c> 之類的路徑穿越；依年月分資料夾，單一資料夾的檔案數不會無限長大。
    /// </summary>
    public static string StorageKeyFor(Guid id, DateTime uploadedAtUtc, string extension) =>
        $"{uploadedAtUtc:yyyy}/{uploadedAtUtc:MM}/{id:N}{extension}";

    /// <summary>
    /// 重新排進佇列：上次失敗、當時沒設定金鑰、或處理中卡太久才可以。
    /// 已經拿到建議的不再重跑：同一張圖的建議固定下來，之後統計一致率才有意義。
    /// </summary>
    /// <exception cref="DomainException">已經有建議。</exception>
    /// <exception cref="AssessmentInProgressException">還在排隊，或 worker 正在初判（還沒逾時）。</exception>
    public void BeginReassessment(DateTime nowUtc)
    {
        if (AiStatus == AiAssessmentStatus.Succeeded)
            throw new DomainException("這張影像已經有 AI 建議，不再重新分析");
        if (!CanReassessAt(status: AiStatus, requestedAtUtc: AiRequestedAtUtc, nowUtc: nowUtc))
            throw new AssessmentInProgressException();

        AiStatus = AiAssessmentStatus.Queued;
        AiRequestedAtUtc = nowUtc;
        AiError = null;
        // 人決定再試一次：重新計次
        AiAttempts = 0;
    }

    /// <summary>
    /// worker 取走這張影像開始初判：排隊中的，或處理中卡太久（上一個 worker 中斷）的。
    /// 已經被取走 <see cref="MaxProcessingAttempts"/> 次都沒結果的，改記成失敗並回 false：呼叫端不要再呼叫模型。
    /// </summary>
    /// <exception cref="AssessmentInProgressException">已經有別的 worker 在處理，或不在佇列裡。</exception>
    public bool BeginProcessing(DateTime nowUtc)
    {
        if (!CanStartProcessingAt(status: AiStatus, requestedAtUtc: AiRequestedAtUtc, nowUtc: nowUtc))
            throw new AssessmentInProgressException();

        AiRequestedAtUtc = nowUtc;
        if (AiAttempts >= MaxProcessingAttempts)
        {
            AiStatus = AiAssessmentStatus.Failed;
            AiError = $"初判處理了 {MaxProcessingAttempts} 次都在中途中斷，請稍後重新初判";
            AiAssessedAtUtc = nowUtc;
            return false;
        }

        AiStatus = AiAssessmentStatus.Processing;
        AiAttempts++;
        return true;
    }

    public void RecordSuggestion(AiSuggestion suggestion, string model, DateTime assessedAtUtc)
    {
        EnsureProcessing();
        AiStatus = AiAssessmentStatus.Succeeded;
        AiVerdict = suggestion.Verdict;
        AiDefectType = suggestion.DefectType;
        AiConfidence = suggestion.Confidence;
        AiReason = suggestion.Reason;
        AiModel = model;
        AiError = null;
        AiAssessedAtUtc = assessedAtUtc;
    }

    public void RecordFailure(string error, DateTime assessedAtUtc)
    {
        EnsureProcessing();
        AiStatus = AiAssessmentStatus.Failed;
        AiError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        AiAssessedAtUtc = assessedAtUtc;
    }

    /// <summary>沒有設定模型：排隊中（剛上傳、剛重新排隊）或 worker 取走後才發現都可以記。</summary>
    public void RecordNotConfigured()
    {
        if (AiStatus is not (AiAssessmentStatus.Queued or AiAssessmentStatus.Processing))
            throw new InvalidOperationException($"影像 {Id} 不在初判佇列中（目前是 {AiStatus}），不能記成沒有設定");
        AiStatus = AiAssessmentStatus.NotConfigured;
        AiError = null;
    }

    /// <summary>
    /// 現在能不能重新初判：失敗、沒設定金鑰，或處理中已經超過 <see cref="StaleAfter"/>。排隊中的不行：worker 會處理它。
    /// 畫面上的「重新初判」按鈕也用這個判斷（由後端算好傳過去），用的是伺服器的時鐘，不受瀏覽器時間影響。
    /// </summary>
    public static bool CanReassessAt(AiAssessmentStatus status, DateTime? requestedAtUtc, DateTime nowUtc) => status switch
    {
        AiAssessmentStatus.Failed or AiAssessmentStatus.NotConfigured => true,
        AiAssessmentStatus.Processing => IsStale(requestedAtUtc: requestedAtUtc, nowUtc: nowUtc),
        _ => false,
    };

    /// <summary>worker 能不能取走：排隊中，或處理中已經超過 <see cref="StaleAfter"/>（上一個 worker 中斷，例如程序重啟）。</summary>
    public static bool CanStartProcessingAt(AiAssessmentStatus status, DateTime? requestedAtUtc, DateTime nowUtc) => status switch
    {
        AiAssessmentStatus.Queued => true,
        AiAssessmentStatus.Processing => IsStale(requestedAtUtc: requestedAtUtc, nowUtc: nowUtc),
        _ => false,
    };

    private static bool IsStale(DateTime? requestedAtUtc, DateTime nowUtc) => requestedAtUtc is null || requestedAtUtc <= nowUtc - StaleAfter;

    // 結果只能寫回「正在進行的那一次」；不是的話是呼叫順序寫錯，不是使用者的錯
    private void EnsureProcessing()
    {
        if (AiStatus != AiAssessmentStatus.Processing)
            throw new InvalidOperationException($"影像 {Id} 不在初判中（目前是 {AiStatus}），不能寫入結果");
    }
}

/// <summary>同一張影像正在初判中，不能同時再開始一次。</summary>
public sealed class AssessmentInProgressException() : Exception("這張影像正在排隊或初判中，請稍後再試");
