// 量測系統實際最常用的幾支查詢 API：每個情境先暖機，再連續打 N 次，取回應時間的中位數。
// 打的是真的 API（EF Core 產生的 SQL 一個字都不改），所以量到的就是使用者會感受到的時間。
// 用法：dotnet run scripts/perf/MeasureApi.cs -- <API 位址> [次數]
//   例：dotnet run scripts/perf/MeasureApi.cs -- http://localhost:5081 15
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

var baseUrl = args.Length > 0 ? args[0].TrimEnd('/') : "http://localhost:5081";
var runs = args.Length > 1 ? int.Parse(args[1]) : 15;
const int WarmUpRuns = 2;

// 範圍對齊 seed-*.sql：資料到台灣 2026-12-13 為止
(string Name, string Path)[] scenarios =
[
    ("良率報表 7 天（依日）", "/api/reports/yield?from=2026-12-07&to=2026-12-13&groupBy=Day"),
    ("良率報表 30 天（依日）", "/api/reports/yield?from=2026-11-14&to=2026-12-13&groupBy=Day"),
    ("良率報表 7 天、單一機台", "/api/reports/yield?from=2026-12-07&to=2026-12-13&groupBy=Day&machine=AOI-03"),
    ("清單預設畫面：7 天 NG 待複判，第 1 頁", "/api/results?from=2026-12-07&to=2026-12-13&verdict=Ng&reviewStatus=Pending&page=1&pageSize=50"),
    ("清單：30 天 NG 色不均，第 1 頁", "/api/results?from=2026-11-14&to=2026-12-13&verdict=Ng&defectType=Mura&page=1&pageSize=50"),
    ("清單：單日全部，第 1 頁", "/api/results?from=2026-12-13&to=2026-12-13&page=1&pageSize=50"),
    ("清單：單日全部，第 200 頁", "/api/results?from=2026-12-13&to=2026-12-13&page=200&pageSize=50"),
];

using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(2) };
// 檔案型 app 預設關掉反射式 JSON 序列化，所以請求自己組字串、回應用 JsonDocument 讀
var login = await http.PostAsync("/api/auth/login",
    new StringContent("""{"username":"viewer","password":"demo-viewer"}""", System.Text.Encoding.UTF8, "application/json"));
login.EnsureSuccessStatusCode();
var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString();
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

Console.WriteLine($"API：{baseUrl}，每個情境暖機 {WarmUpRuns} 次後量 {runs} 次");
Console.WriteLine("| 情境 | 中位數 (ms) | 最快 (ms) | 最慢 (ms) | 回傳 |");
Console.WriteLine("|---|---:|---:|---:|---|");
foreach (var (name, path) in scenarios)
{
    for (var i = 0; i < WarmUpRuns; i++) await TimeOnce(path);
    var samples = new List<(double Ms, string Summary)>();
    for (var i = 0; i < runs; i++) samples.Add(await TimeOnce(path));
    var sorted = samples.Select(s => s.Ms).Order().ToList();
    Console.WriteLine($"| {name} | {Median(sorted):0.0} | {sorted[0]:0.0} | {sorted[^1]:0.0} | {samples[^1].Summary} |");
}

async Task<(double Ms, string Summary)> TimeOnce(string path)
{
    var watch = Stopwatch.StartNew();
    using var response = await http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    watch.Stop();
    response.EnsureSuccessStatusCode();
    return (watch.Elapsed.TotalMilliseconds, Summarize(body));
}

// 順便印出回了什麼，確認每次量的是有資料的查詢，不是空結果
static string Summarize(string json)
{
    var root = JsonDocument.Parse(json).RootElement;
    return root.ValueKind == JsonValueKind.Array
        ? $"{root.GetArrayLength()} 組"
        : $"total {root.GetProperty("total").GetInt32()}、本頁 {root.GetProperty("items").GetArrayLength()} 筆";
}

static double Median(IReadOnlyList<double> sorted) =>
    sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
