namespace AoiTracker.Domain;

public enum AoiVerdict
{
    Ok,
    Ng,
}

// 只有 NG 片才有缺陷類型
public enum DefectType
{
    Scratch,
    Particle,
    Mura,
    DeadPixel,
    Other,
}

public enum ReviewStatus
{
    NotRequired,
    Pending,
    ConfirmedDefect,
    FalseCall,
}
