# AOI 不良品追蹤系統

模擬光電產線的 AOI（自動光學檢測）結果管理：匯入機台輸出的 CSV、人工複判不良品、統計良率並匯出 Excel 報表，再透過 REST API 提供給 MES／ERP 串接。

用 **C#／ASP.NET Core＋EF Core＋Oracle** 實作，前端是 Vue 3。以 Claude Code 輔助開發，流程是先寫規格、審過才實作，規格見 [`docs/spec.md`](docs/spec.md)。

![良率報表](docs/images/report.png)

## 功能

| 功能 | 說明 |
|---|---|
| CSV 匯入 | 逐列驗證：機台代碼、時間格式、判定值、缺陷類型。錯誤列略過並回報行號與原因，其餘照常匯入；重複資料自動略過 |
| 不良品查詢 | 依日期、機台、判定、缺陷類型、複判狀態篩選，分頁 |
| 人工複判 | 把 AOI 判 NG 的面板複判為「真不良」或「誤判」；只能對待複判的 NG 片操作 |
| 良率報表 | AOI 良率、實際良率（扣除誤判）、誤判率，可依日或依機台統計；缺陷分佈 |
| Excel 匯出 | 依日良率、依機台良率、缺陷分佈三個工作表，數字與 API 一致 |
| REST API | 8 支 API，Swagger 文件，錯誤統一為 RFC 7807 Problem Details |

| 匯入與驗證 | 複判 |
|---|---|
| ![匯入](docs/images/import.png) | ![複判](docs/images/results.png) |

## 架構

```
┌──────────────┐    /api     ┌────────────────────────────────────────────┐    ┌──────────────┐
│  Vue 3 前端   │ ──────────▶ │ AoiTracker.Api（Controllers、匯入、Excel） │ ─▶ │ Oracle 23ai  │
│ ECharts 圖表  │             │        │                                    │    │   Free       │
└──────────────┘             │        ▼                                    │    └──────────────┘
                             │ AoiTracker.Domain（純邏輯，無 I/O）          │           ▲
                             │  ・CSV 解析與驗證  ・良率計算  ・複判規則    │           │
                             │ AoiTracker.Infrastructure（EF Core）──────────────────────┘
                             └────────────────────────────────────────────┘
```

設計重點：

- **純邏輯與 I/O 分開**：CSV 驗證、良率計算、複判規則都寫在 `Domain`，不碰資料庫和檔案，用 xUnit 直接測，不需要 mock。資料庫讀寫、檔案上傳、Excel 輸出放在外層。
- **建立時就驗證**：複判內容用 `ReviewDecision.Create` 建立，建立當下就檢查狀態、人員、時間，之後使用的地方不必重複檢查。
- **時間一律存 UTC**：CSV 的時間視為台灣時間，匯入時轉 UTC；報表「依日」用台灣日期分組，避免台灣凌晨 0～8 點的資料被算到前一天。
- **防重複匯入**：`(面板序號, 檢測時間, 機台)` 設唯一索引，匯入前先查已存在的資料（Oracle `IN` 清單上限 1000，分批查詢）。

## 技術

| 層 | 技術 |
|---|---|
| 後端 | .NET 10、ASP.NET Core Web API、Swagger |
| 資料存取 | EF Core 10＋Oracle 官方 provider、Code-first migration |
| 資料庫 | Oracle Database 23ai Free（Docker） |
| 報表 | ClosedXML |
| 測試 | xUnit |
| 前端 | Vue 3、TypeScript、Vite、ECharts |
| 環境 | Docker Compose |

## 執行

需要 Docker、.NET 10 SDK（只跑 compose 不需要）、Node.js＋pnpm（前端）。

```bash
# 1. 設定資料庫密碼
cp .env.example .env          # 編輯 .env，改掉兩個 change-me

# 2. 啟動 Oracle＋API（第一次會下載映像檔、自動建立資料表）
docker compose up -d --build
# Swagger：http://localhost:5080/swagger

# 3. 啟動前端
cd web && pnpm install && pnpm dev
# http://localhost:5173

# 4. 匯入範例資料：在「匯入」頁拖放 samples/ 裡的 CSV
```

範例資料由 [`scripts/GenerateSamples.cs`](scripts/GenerateSamples.cs) 產生（7 天 × 3 台機台 × 每天 500 片，固定亂數種子）：

```bash
dotnet run scripts/GenerateSamples.cs -- samples 2026-12-13
```

### 本機直接跑 API（不用容器）

```bash
dotnet user-secrets set "ConnectionStrings:Aoi" "User Id=aoi;Password=<APP_USER_PASSWORD>;Data Source=localhost:1521/FREEPDB1" --project src/AoiTracker.Api
dotnet tool restore
dotnet ef database update --project src/AoiTracker.Infrastructure --startup-project src/AoiTracker.Api
dotnet run --project src/AoiTracker.Api --urls http://localhost:5080
```

### 測試

```bash
dotnet test
```

## API

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/batches` | 上傳 CSV（multipart，上限 5 MB） |
| GET | `/api/batches` | 匯入紀錄 |
| GET | `/api/results` | 查詢檢測結果（`from`、`to` 為台灣日期，含頭含尾） |
| PATCH | `/api/results/{id}/review` | 人工複判 |
| GET | `/api/reports/yield` | 良率（`groupBy=Day\|Machine`） |
| GET | `/api/reports/defects` | 缺陷分佈 |
| GET | `/api/reports/yield.xlsx` | 匯出 Excel |
| GET | `/api/machines` | 機台清單 |

## 之後可以做的

- 登入與角色權限（品保人員才能複判）
- 複判歷史（稽核軌跡）
- 瑕疵影像檢視
- 模擬舊系統：用 WinForms 做一版，再說明遷移到 Web 的過程
