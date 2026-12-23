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

// 檢視者只能查詢與看報表；品管人員另外可以匯入與複判
public enum UserRole
{
    Viewer,
    Qa,
}

public enum ReviewStatus
{
    NotRequired,
    Pending,
    ConfirmedDefect,
    FalseCall,
}
