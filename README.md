# AOI 不良品追蹤系統

[![CI](https://github.com/ChecheHuang/aoi-defect-tracker/actions/workflows/ci.yml/badge.svg)](https://github.com/ChecheHuang/aoi-defect-tracker/actions/workflows/ci.yml)

光電產線的 AOI 機台每檢測完一批面板會吐出一份 CSV。這個系統把 CSV 匯入資料庫，讓品保人員複判機台判成 NG 的面板（真的不良，還是誤判），再算出每天、每台機台的良率，匯出 Excel 給主管。MES 或 ERP 可以透過 API 拿同一份資料。

後端是 C# / ASP.NET Core，資料庫可用設定切換 Oracle 或 SQL Server，前端用 Vue 3，全部用 Docker 容器執行。開發時用 Claude Code 輔助，先寫規格（[docs/spec.md](docs/spec.md)）再實作；設計決定、取捨與已知限制見 [docs/design.md](docs/design.md)。

![良率報表](docs/images/report.png)

## 架構

```mermaid
flowchart LR
    Browser --> Nginx["Nginx（Vue 靜態檔）"]
    Nginx -- "/api" --> API["ASP.NET Core API"]
    MES["MES / ERP"] --> API
    API -- "Database:Provider" --> Oracle[(Oracle)]
    API -- "Database:Provider" --> SQLServer[(SQL Server)]
```

專案分層，相依方向由外往內：

| 專案 | 內容 |
|---|---|
| `AoiTracker.Domain` | CSV 驗證、良率計算、複判規則；純函式，不碰資料庫 |
| `AoiTracker.Infrastructure` | EF Core 的 DbContext 與模型設定，與資料庫無關 |
| `AoiTracker.Migrations.Oracle`／`.SqlServer` | 各 provider 自己的 migration 與套件 |
| `AoiTracker.Api` | Controller、CSV 匯入、報表、Excel 匯出，依設定選 provider |
| `web/` | Vue 3 前端與 Nginx 設定 |

## 功能

匯入 CSV 時每一列分開驗證，有問題的列會跳過並回報第幾行、哪裡錯，其他列照常寫入。同一片面板重複匯入會自動略過。

複判只能對還沒複判過的 NG 片做。複判成誤判的面板會被算回良品，所以報表裡有兩種良率：機台判定的 AOI 良率，以及扣掉誤判後的實際良率。

| 匯入 | 複判 |
|---|---|
| ![匯入](docs/images/import.png) | ![複判](docs/images/results.png) |

## 實作上的幾個決定

CSV 驗證、良率計算和複判規則放在 `AoiTracker.Domain`，這一層不碰資料庫也不讀檔，所以單元測試不用 mock。測試時還抓到一個問題：`Enum.TryParse("2")` 會把數字當成合法的缺陷類型，後來改成只認名稱。

時間在資料庫裡一律存 UTC。CSV 的時間是產線的台灣時間，匯入時轉換；報表依日統計時用台灣日期分組，不然台灣凌晨 0 到 8 點的資料會被算到前一天。

報表在資料庫裡彙總：依（台灣日期、機台、判定、缺陷、複判狀態）`GROUP BY` 計數，只傳回幾十列，良率公式再交給 Domain 計算。最早的版本是把每片面板的明細都拉回 API 再算，一週一萬片還好，產線一天幾十萬片時，記憶體和傳輸量都會跟著漲。台灣日期在 SQL 裡算，EF Core 會翻成 `TRUNC("InspectedAtUtc" + NUMTODSINTERVAL(8, 'HOUR'))`。

Oracle 有兩個地方要另外處理。`IN` 最多只能放 1000 個值，所以查重複資料時要分批；`TIMESTAMP` 讀回來不帶時區，要用 EF Core 的 ValueConverter 補上 UTC，不然 API 回傳的時間會少掉結尾的 `Z`。

兩個品保人員可能同時打開同一片 NG 複判。`ReviewStatus` 設成 EF Core 的併發權杖，UPDATE 會多帶 `WHERE "ReviewStatus" = 'Pending'`，後送出的那位更新不到任何列，API 回 409，請他重新查詢，不會默默蓋掉前一個人的判定。用樂觀鎖而不是 `SELECT ... FOR UPDATE`，是因為同一片被兩人搶的機率低，不值得每次複判都鎖列。

## 技術

.NET 10、ASP.NET Core Web API、EF Core 10（Oracle 或 SQL Server，用設定切換）、Oracle Database 23ai Free／SQL Server 2022、ClosedXML、xUnit。前端是 Vue 3 + TypeScript + Vite，圖表用 ECharts。本機環境用 Docker Compose。

## 執行

只需要 Docker，不用另外裝 .NET SDK 或 Node.js：

```bash
cp .env.example .env          # 把兩個 change-me 改成自己的密碼
docker compose up -d --build  # Oracle + API + 前端（Nginx），第一次會自動建資料表
# 網頁:    http://localhost:8080
# Swagger: http://localhost:5080/swagger
# 健康檢查: /healthz/live（程序活著）、/healthz/ready（連得上資料庫）
```

Nginx 提供 Vue build 的靜態檔，並把 `/api` 轉發給 API 容器。要改前端的話可以另外跑開發伺服器（需要 Node.js 和 pnpm）：

```bash
cd web && pnpm install && pnpm dev
# http://localhost:5173
```

`samples/` 裡有 7 天、3 台機台的範例 CSV，在匯入頁拖進去就能看到報表。這些檔案是用 `scripts/GenerateSamples.cs` 產生的：

```bash
dotnet run scripts/GenerateSamples.cs -- samples 2026-12-13
```

## 換成 SQL Server

用 `Database:Provider`（`Oracle` 或 `SqlServer`，預設 Oracle）切換資料庫。兩個 provider 的 migration 分別放在 `src/AoiTracker.Migrations.Oracle`、`src/AoiTracker.Migrations.SqlServer`，API 啟動時依設定指向對應的 migration 專案。

```bash
# .env 加上 MSSQL_SA_PASSWORD（至少 8 碼，含大小寫、數字、符號）
docker compose -f compose.sqlserver.yaml up -d --build   # SQL Server + API + 前端
# 網頁: http://localhost:8080
```

Oracle 與 SQL Server 兩組 compose 的埠號相同，不要同時啟動。新增 migration 時兩邊各跑一次（舉例是 SQL Server）：

```bash
Database__Provider=SqlServer dotnet ef migrations add <名稱> --project src/AoiTracker.Migrations.SqlServer --startup-project src/AoiTracker.Api --output-dir Migrations
```

CI 會用真的 SQL Server 容器套 migration，再匯入範例 CSV 並查報表。

不用容器、直接在本機跑 API：

```bash
dotnet user-secrets set "ConnectionStrings:Aoi" "User Id=aoi;Password=<APP_USER_PASSWORD>;Data Source=localhost:1521/FREEPDB1" --project src/AoiTracker.Api
dotnet tool restore
dotnet ef database update --project src/AoiTracker.Migrations.Oracle --startup-project src/AoiTracker.Api
dotnet run --project src/AoiTracker.Api --urls http://localhost:5080
```

測試：`dotnet test`。`AoiTracker.Api.Tests` 用 Testcontainers 啟動真的資料庫容器，所以需要 Docker。預設用 SQL Server；設環境變數 `AOI_TEST_DATABASE=Oracle` 就改用 Oracle 跑同一套測試（第一次要下載約 6.5GB 的映像）。

## CI

`.github/workflows/ci.yml` 在 push 與 PR 時執行：

| Job | 做什麼 |
|---|---|
| `dotnet` | build、跑全部測試；整合測試在 SQL Server 與 Oracle 各跑一次 |
| `sqlserver` | 啟動 SQL Server 服務容器，套 migration，匯入範例 CSV 並查報表 |
| `docker-image` | 建置 API 與前端 image；push 到 main 時推到 `ghcr.io` |

## API

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/batches` | 上傳 CSV（上限 5 MB） |
| GET | `/api/batches` | 匯入紀錄 |
| GET | `/api/results` | 查詢檢測結果，`from`、`to` 是台灣日期 |
| PATCH | `/api/results/{id}/review` | 複判 |
| GET | `/api/reports/yield` | 良率，`groupBy=Day` 或 `Machine` |
| GET | `/api/reports/defects` | 缺陷分佈 |
| GET | `/api/reports/yield.xlsx` | 匯出 Excel |
| GET | `/api/machines` | 機台清單 |
| GET | `/healthz/live`、`/healthz/ready` | 健康檢查（ready 會確認資料庫） |

錯誤回傳 RFC 7807 Problem Details。

## 還沒做

登入和權限、複判歷史、瑕疵影像、部署到雲端。另外想做一版 WinForms，模擬舊系統再遷移到 Web 的過程。
