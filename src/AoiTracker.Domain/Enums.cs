namespace AoiTracker.Domain;

/// <summary>AOI 機台對單片面板的判定。</summary>
public enum AoiVerdict
{
    Ok,
    Ng,
}

/// <summary>缺陷類型；只有 NG 片才有。</summary>
public enum DefectType
{
    Scratch,
    Particle,
    Mura,
    DeadPixel,
    Other,
}

/// <summary>人工複判狀態。OK 片不需要複判。</summary>
public enum ReviewStatus
{
    NotRequired,
    Pending,
    ConfirmedDefect,
    FalseCall,
}
