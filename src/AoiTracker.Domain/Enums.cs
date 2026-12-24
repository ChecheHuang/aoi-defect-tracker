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

// 檢視者只能查詢與看報表；品管人員另外可以匯入與複判。
// 依權限由低到高排列：EntraRoleMap.Resolve 有多個 App Role 時取最大值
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

// 匯入紀錄的來源：品管人員在網頁上傳，或機台丟進共用資料夾由背景服務自動匯入
public enum BatchSource
{
    Upload,
    Inbox,
}
