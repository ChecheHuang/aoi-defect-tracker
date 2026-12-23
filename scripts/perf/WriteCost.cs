#:package Oracle.ManagedDataAccess.Core@23.26.400
#:package Microsoft.Data.SqlClient@6.1.8
#:property PublishAot=false
// 寫入成本：建一張跟 INSPECTION_RESULTS 同結構的暫存表，分別套「調整前」與「調整後」的索引組合，
// 各寫入 10 萬列（一般 INSERT，每一列都要維護所有索引），量耗時與兩個被換掉的索引的大小。
// 兩種組合交替做 5 輪取中位數；時間在這台主機上用 Stopwatch 量，不用容器裡的時鐘
// （Docker Desktop 的 VM 時鐘實測會前後跳好幾秒，資料庫自己算的經過時間不可靠）。
// 不動到正式資料表。用法：
//   dotnet run scripts/perf/WriteCost.cs -- oracle "User Id=aoi;Password=...;Data Source=localhost:1522/FREEPDB1"
//   dotnet run scripts/perf/WriteCost.cs -- sqlserver "Server=localhost,1434;Database=aoi;User Id=sa;Password=...;TrustServerCertificate=True"
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

if (args.Length < 2) throw new ArgumentException("用法：WriteCost.cs <oracle|sqlserver> <連線字串>");
var isOracle = args[0] switch
{
    "oracle" => true,
    "sqlserver" => false,
    _ => throw new ArgumentException($"不支援的資料庫：{args[0]}"),
};
const int Rounds = 5;
const int Rows = 100_000;

// 識別字的引號兩邊不同；其餘 DDL 一樣
string Q(string name) => isOracle ? $"\"{name}\"" : $"[{name}]";
string Table = Q("PERF_WRITE_TEST");

string[] commonIndexes =
[
    $"CREATE UNIQUE INDEX {Q("W_UQ")} ON {Table} ({Q("PanelSerial")}, {Q("InspectedAtUtc")}, {Q("MachineId")})",
    $"CREATE INDEX {Q("W_BATCH")} ON {Table} ({Q("BatchId")})",
    $"CREATE INDEX {Q("W_MACHINE")} ON {Table} ({Q("MachineId")})",
];
var variants = new (string Label, string[] Indexes)[]
{
    ("調整前", [
        $"CREATE INDEX {Q("W_A")} ON {Table} ({Q("InspectedAtUtc")})",
        $"CREATE INDEX {Q("W_B")} ON {Table} ({Q("ReviewStatus")})",
    ]),
    ("調整後", [
        // 跟 QueryIndexes migration 相同：IX_INSPECTION_RESULTS_TimeRange、IX_INSPECTION_RESULTS_ReviewQueue
        $"CREATE INDEX {Q("W_A")} ON {Table} ({Q("InspectedAtUtc")}, {Q("Id")}, {Q("MachineId")}, {Q("AoiVerdict")}, {Q("DefectType")}, {Q("ReviewStatus")})",
        $"CREATE INDEX {Q("W_B")} ON {Table} ({Q("ReviewStatus")}, {Q("AoiVerdict")}, {Q("InspectedAtUtc")}, {Q("Id")})",
    ]),
};

await using DbConnection connection = isOracle ? new OracleConnection(args[1]) : new SqlConnection(args[1]);
await connection.OpenAsync();

var results = variants.ToDictionary(v => v.Label, _ => new List<(double Ms, double IndexMb)>());
for (var round = 1; round <= Rounds; round++)
{
    foreach (var (label, indexes) in variants)
    {
        await DropTestTableAsync();
        await ExecAsync(isOracle
            ? $"CREATE TABLE {Table} AS SELECT * FROM {Q("INSPECTION_RESULTS")} WHERE 1 = 0"
            : $"SELECT TOP (0) * INTO {Table} FROM {Q("INSPECTION_RESULTS")}");
        await ExecAsync($"ALTER TABLE {Table} ADD CONSTRAINT {Q("W_PK")} PRIMARY KEY ({Q("Id")})");
        foreach (var ddl in commonIndexes.Concat(indexes)) await ExecAsync(ddl);

        const string Columns = "\"Id\", \"BatchId\", \"MachineId\", \"PanelSerial\", \"InspectedAtUtc\", \"AoiVerdict\", \"DefectType\", \"ReviewStatus\", \"ReviewedBy\", \"ReviewedAtUtc\", \"ReviewNote\"";
        var columns = isOracle ? Columns : Columns.Replace('"', ' ').Trim();
        var insert = $"INSERT INTO {Table} ({columns}) SELECT {columns} FROM {Q("INSPECTION_RESULTS")} WHERE {Q("Id")} <= {Rows}";
        // SELECT INTO 會把 IDENTITY 帶過去，SQL Server 要明確允許寫入 Id
        if (!isOracle) insert = $"SET IDENTITY_INSERT {Table} ON; {insert}; SET IDENTITY_INSERT {Table} OFF;";

        var watch = Stopwatch.StartNew();
        await ExecAsync(insert);
        watch.Stop();
        results[label].Add((watch.Elapsed.TotalMilliseconds, await ChangedIndexesMbAsync()));
        Console.WriteLine($"第 {round} 輪 {label}：{watch.Elapsed.TotalMilliseconds:0} ms");
    }
}
await DropTestTableAsync();

Console.WriteLine($"| 索引組合 | 寫入 {Rows:N0} 列耗時中位數 (ms) | 被調整的兩個索引合計 (MB) |");
Console.WriteLine("|---|---:|---:|");
foreach (var (label, samples) in results)
{
    var sorted = samples.Select(s => s.Ms).Order().ToList();
    Console.WriteLine($"| {label} | {sorted[sorted.Count / 2]:0} | {samples[^1].IndexMb:0.0} |");
}

async Task ExecAsync(string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.CommandTimeout = 600;
    await command.ExecuteNonQueryAsync();
}

async Task DropTestTableAsync() => await ExecAsync(isOracle
    ? $"BEGIN EXECUTE IMMEDIATE 'DROP TABLE {Table} PURGE'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;"
    : $"DROP TABLE IF EXISTS {Table}");

async Task<double> ChangedIndexesMbAsync()
{
    await using var command = connection.CreateCommand();
    command.CommandText = isOracle
        ? "SELECT SUM(bytes) / 1024 / 1024 FROM user_segments WHERE segment_name IN ('W_A', 'W_B')"
        : """
          SELECT SUM(ps.used_page_count) * 8 / 1024.0 FROM sys.dm_db_partition_stats ps
          JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
          WHERE i.object_id = OBJECT_ID('PERF_WRITE_TEST') AND i.name IN ('W_A', 'W_B')
          """;
    return Convert.ToDouble(await command.ExecuteScalarAsync());
}
