namespace AoiTracker.Domain.Images;

public enum AiAssessmentStatus
{
    /// <summary>沒有設定視覺模型的金鑰：影像照樣能存、能看，只是沒有建議。</summary>
    NotConfigured,
    /// <summary>已送出、還沒拿到結果（或處理到一半程序中斷）。</summary>
    Pending,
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

    public const int MaxErrorLength = 500;

    /// <summary>只有 AOI 判 NG 的面板才需要瑕疵影像。</summary>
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
            AiStatus = AiAssessmentStatus.Pending,
        };
    }

    /// <summary>
    /// 儲存鍵：<c>yyyy/MM/{guid}.png</c>。只由系統產生的值組成，沒有任何使用者輸入，
    /// 所以不會出現 <c>../</c> 之類的路徑穿越；依年月分資料夾，單一資料夾的檔案數不會無限長大。
    /// </summary>
    public static string StorageKeyFor(Guid id, DateTime uploadedAtUtc, string extension) =>
        $"{uploadedAtUtc:yyyy}/{uploadedAtUtc:MM}/{id:N}{extension}";

    /// <summary>已經拿到建議的不再重跑：同一張圖的建議固定下來，之後統計一致率才有意義。</summary>
    public bool CanReassess => AiStatus != AiAssessmentStatus.Succeeded;

    public void RecordSuggestion(AiSuggestion suggestion, string model, DateTime assessedAtUtc)
    {
        EnsureReassessable();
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
        EnsureReassessable();
        AiStatus = AiAssessmentStatus.Failed;
        AiError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        AiAssessedAtUtc = assessedAtUtc;
    }

    public void RecordNotConfigured()
    {
        EnsureReassessable();
        AiStatus = AiAssessmentStatus.NotConfigured;
        AiError = null;
    }

    private void EnsureReassessable()
    {
        if (!CanReassess) throw new DomainException("這張影像已經有 AI 建議，不再重新分析");
    }
}
