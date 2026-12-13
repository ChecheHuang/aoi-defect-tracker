// 產生展示用的 AOI 檢測結果 CSV：7 天 × 3 台機台 × 每天約 500 片，NG 率約 3～8%。
// 用法：dotnet run scripts/GenerateSamples.cs -- [輸出資料夾] [結束日期 yyyy-MM-dd]
// 固定亂數種子，每次產生的內容都一樣，方便重現展示與測試。

var outputDir = args.Length > 0 ? args[0] : "samples";
var endDate = args.Length > 1 ? DateOnly.Parse(args[1]) : new DateOnly(2026, 12, 13);
const int Days = 7;
const int PanelsPerMachinePerDay = 500;

string[] machines = ["AOI-01", "AOI-02", "AOI-03"];
// 機台 03 較舊，NG 率偏高，報表上可以看出差異
var ngRate = new Dictionary<string, double> { ["AOI-01"] = 0.03, ["AOI-02"] = 0.05, ["AOI-03"] = 0.08 };
// 刮傷、異物最常見；色不均與壞點較少
(string Type, double Weight)[] defects = [("Scratch", 0.35), ("Particle", 0.3), ("Mura", 0.15), ("DeadPixel", 0.12), ("Other", 0.08)];

var random = new Random(20261213);
Directory.CreateDirectory(outputDir);

foreach (var day in Enumerable.Range(0, Days).Select(offset => endDate.AddDays(offset - Days + 1)))
{
    var lines = new List<string> { "machine_code,panel_serial,inspected_at,verdict,defect_type" };
    foreach (var machine in machines)
    {
        var shiftStart = day.ToDateTime(new TimeOnly(8, 0));
        for (var i = 1; i <= PanelsPerMachinePerDay; i++)
        {
            var at = shiftStart.AddSeconds(i * 60 + random.Next(0, 30));
            var serial = $"P{day:yyyyMMdd}-{machine[^2..]}-{i:D4}";
            var isNg = random.NextDouble() < ngRate[machine];
            lines.Add(isNg
                ? $"{machine},{serial},{at:yyyy-MM-dd'T'HH:mm:ss},NG,{PickDefect(random.NextDouble())}"
                : $"{machine},{serial},{at:yyyy-MM-dd'T'HH:mm:ss},OK,");
        }
    }
    var path = Path.Combine(outputDir, $"aoi-{day:yyyyMMdd}.csv");
    File.WriteAllLines(path, lines);
    Console.WriteLine($"{path}：{lines.Count - 1} 列");
}

// 另外產生一份含錯誤列的檔案，用來展示匯入驗證
File.WriteAllLines(Path.Combine(outputDir, "aoi-with-errors.csv"),
[
    "machine_code,panel_serial,inspected_at,verdict,defect_type",
    $"AOI-01,PERR-0001,{endDate:yyyy-MM-dd}T20:00:00,OK,",
    $"AOI-99,PERR-0002,{endDate:yyyy-MM-dd}T20:00:01,OK,",
    $"AOI-01,PERR-0003,{endDate:yyyy-MM-dd}T20:00:02,NG,",
    $"AOI-01,PERR-0004,{endDate:yyyy/MM/dd} 20:00:03,OK,",
    $"AOI-02,PERR-0005,{endDate:yyyy-MM-dd}T20:00:04,NG,Crack",
]);

string PickDefect(double roll)
{
    var cumulative = 0.0;
    foreach (var (type, weight) in defects)
    {
        cumulative += weight;
        if (roll < cumulative) return type;
    }
    return defects[^1].Type;
}
