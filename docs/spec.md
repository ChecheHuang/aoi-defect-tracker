# AOI 不良品追蹤系統 — 規格 v1.1

> 狀態：2026-12-13 審核通過，開始實作。v1.1（2026-12-15）對齊實作：資料庫改為 Oracle／SQL Server 可切換、分層加入 Migrations 專案、CSV 時間格式改寫精確。
> 目的：模擬光電產線的 AOI（自動光學檢測）結果管理，練習 C#／ASP.NET Core、EF Core、Oracle，並展示資料匯入、報表與系統整合。

## 1. 情境

產線上每台 AOI 機台檢測完一批面板，會輸出一份 CSV。品保人員要：

1. 把 CSV 匯入系統。
2. 查詢被判為不良（NG）的面板，人工複判是「真不良」還是「誤判」。
3. 看每天、每台機台的良率與缺陷分佈，匯出 Excel 報表給主管。
4. 讓 MES／ERP 透過 API 查詢良率與不良紀錄。

## 2. 範圍

| MVP 要做 | MVP 不做 |
|---|---|
| CSV 匯入（含驗證與錯誤回報） | 登入與權限（MVP 之後已加：示範帳號、檢視者與品管兩種角色；選用的 Microsoft Entra ID 單一登入） |
| 不良品查詢、篩選、分頁 | 即時串接真實機台 |
| 人工複判（真不良／誤判） | 圖片儲存與瑕疵影像檢視（MVP 之後已加：上傳、檢視、Gemini 初判建議，初判在背景佇列執行） |
| 良率報表＋匯出 Excel | 多語系 |
| 對外 REST API＋Swagger | 部署到雲端（先跑在本機 Docker） |
| | 即時串接真實機台（MVP 之後已加：機台把檔案丟進共用資料夾，背景服務自動匯入） |

## 3. 資料模型

### Machine（機台）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | int | PK |
| Code | string(20) | 機台代碼，例 `AOI-01`，唯一 |
| Line | string(20) | 產線，例 `L1` |

### InspectionBatch（一次匯入）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | int | PK |
| FileName | string | 原始檔名 |
| ImportedAt | DateTime | 匯入時間 |
| TotalRows | int | 檔案總列數 |
| AcceptedRows | int | 成功匯入列數 |
| Source | enum | `Upload`（網頁上傳）／`Inbox`（收件夾自動匯入） |
| SourceFileSha256 | string(64)? | 自動匯入、且每一列都沒錯的檔案內容雜湊，唯一；手動上傳或有錯誤列的是 null。重啟後認出「已經完整匯入過」的檔案；有錯誤列的檔案修好後可以重丟 |

### InspectionResult（一片面板的一次檢測）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long | PK |
| BatchId | int | FK → InspectionBatch |
| MachineId | int | FK → Machine |
| PanelSerial | string(30) | 面板序號 |
| InspectedAt | DateTime | 檢測時間 |
| AoiVerdict | enum | `OK`／`NG`（機台判定） |
| DefectType | enum? | NG 才有：`Scratch` 刮傷、`Particle` 異物、`Mura` 色不均、`DeadPixel` 壞點、`Other` |
| ReviewStatus | enum | `NotRequired`（OK 片）／`Pending`／`ConfirmedDefect` 真不良／`FalseCall` 誤判 |
| ReviewedBy | string? | 複判人員的帳號；API 另外回傳查詢當下的顯示名稱 `reviewedByName` |
| ReviewedAt | DateTime? | 複判時間 |
| ReviewNote | string? | 備註 |

**唯一鍵**：`(PanelSerial, InspectedAt, MachineId)`，避免同一筆資料重複匯入。

### DefectImage（NG 面板的瑕疵影像）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long | PK |
| ResultId | long | FK → InspectionResult，只限 AOI 判 NG 的面板 |
| StorageKey | string(100) | 檔案儲存的鍵（`yyyy/MM/{guid}.png`），系統產生，唯一 |
| ContentType | string(50) | 依檔案簽章判斷：`image/png`／`image/jpeg` |
| SizeBytes | long | 上限 5 MB |
| Sha256 | string(64) | 內容雜湊；`(ResultId, Sha256)` 唯一，擋重複上傳 |
| UploadedBy／UploadedAt | string／DateTime | 上傳者帳號與時間（UTC） |
| AiStatus | enum | `NotConfigured`／`Queued`（排隊中）／`Processing`（處理中）／`Succeeded`／`Failed`；佇列就是這一欄 |
| AiVerdict、AiDefectType、AiConfidence、AiReason | | AI 建議：真不良或誤判、疑似缺陷類型、信心（0～1）、理由；只是建議，不改 ReviewStatus |
| AiModel、AiError、AiAssessedAt | | 用的模型、失敗原因（概括，細節在 log）、初判完成時間 |
| AiAttempts | int | 這一輪排隊以來被 worker 取走幾次；到 3 次還沒結果就記成失敗，重新初判時歸零 |
| AiRequestedAt | DateTime? | 排隊中是進佇列的時間、處理中是 worker 取走的時間；與 AiStatus 一起當併發權杖，處理中超過 60 秒 worker 自動接手、人也可以重試 |

影像檔本身放在檔案儲存（Docker volume），不進資料庫。

### YieldAlert（良率告警事件）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long | PK |
| Rule | enum | `LowActualYield`（實際良率過低）／`FalseCallRateSpike`（誤判率突然升高） |
| MachineCode／TaiwanDate | string(20)／date | 哪台機台、哪個台灣日期；`(Rule, MachineCode, TaiwanDate)` 唯一，同一事件只記一次 |
| Observed／Threshold／SampleSize | double／double／int | 觀察到的值、門檻、片數（誤判率規則是已複判片數） |
| Message | string(500) | 送出的文字 |
| CreatedAt | DateTime | 建立時間（UTC） |
| DeliveryStatus | enum | `Pending`／`Delivered`／`Failed`（5 次都失敗後放棄） |
| Attempts、NextAttemptAt、LastError、DeliveredAt | | 送了幾次（併發權杖）、下次什麼時候送、最後一次失敗原因、送成功的時間 |

### AppUser（帳號）
| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | int | PK |
| Username | string(50) | 帳號，唯一，一律小寫；複判紀錄的 `ReviewedBy` 存的就是它。Microsoft 登入建立的帳號是 `entra-<oid>` |
| DisplayName | string(50) | 顯示名稱；Microsoft 登入的帳號每次登入以 token 的 `name`（沒有時用 `preferred_username`）更新 |
| PasswordHash | string(200)? | `PasswordHasher` 的雜湊；Microsoft 登入建立的帳號是 null，不能用帳號密碼登入 |
| Role | enum | `Viewer`／`Qa`；Microsoft 登入的帳號每次登入依 App Roles（或 oid 對照表）重新決定 |
| ExternalProvider／ExternalTenantId／ExternalSubject | string(20)?／string(36)?／string(36)? | 外部身分：`Entra`、租用戶 ID（`tid`）、使用者物件 ID（`oid`），小寫 GUID；三欄一起唯一。本系統自己的帳號都是 null |

### Microsoft 登入的角色對應（設定 `Entra:RoleMap`，預設 `AOI.QA=Qa`；`Entra:ObjectIdRoles`，預設空白）
- `Entra:RoleMap` 格式 `App Role 名稱=Viewer 或 Qa`，逗號分隔；App Role 名稱分大小寫。
- `Entra:ObjectIdRoles` 格式 `oid=Viewer 或 Qa`，鍵只能是 GUID（不收 email、UPN）。
- 只有主租用戶的人才看角色設定：單一租用戶是 `Entra:TenantId`，多租用戶是 `Entra:HomeTenantId`（沒設就沒有主租用戶）；其他租用戶的人一律是檢視者。
- 主租用戶的人：token 的 `roles` 有對得上 `RoleMap` 的就用它，多個取權限最高的（品管人員 > 檢視者）；一個都對不上（或沒有 `roles`）才看 `ObjectIdRoles`；都沒有就是檢視者。

### 良率定義
- **AOI 良率** = AOI 判 OK 片數 ÷ 總片數
- **實際良率** = （AOI 判 OK＋複判為誤判）÷ 總片數；尚未複判的 NG 片暫時算不良
- **誤判率** = 誤判片數 ÷ 已複判的 NG 片數

### 告警規則（預設門檻，設定 `Alerts:*`）
- **實際良率過低**：某機台某台灣日期至少 100 片，實際良率 < 92%。
- **誤判率突然升高**：某機台某日與前 7 天（不含當天）都至少 10 片已複判，當天誤判率 − 前 7 天誤判率 ≥ 30 個百分點。
- 匯入完成後（網頁上傳與自動匯入）與複判後評估有變動的機台日；`Alerts:WebhookUrl` 沒設定就停用。

## 4. CSV 格式

```csv
machine_code,panel_serial,inspected_at,verdict,defect_type
AOI-01,P20261213-0001,2026-12-13T08:15:02,OK,
AOI-01,P20261213-0002,2026-12-13T08:15:09,NG,Scratch
```

驗證規則（每列獨立驗證，錯的列略過、記錄原因，其餘照常匯入）：
- `machine_code` 必須是已存在的機台
- `panel_serial` 必填，最多 30 字，只能有英數字與 `.`、`_`、`-`（收件夾的影像檔名用同一條規則）
- `inspected_at` 必須是 `yyyy-MM-ddTHH:mm:ss`（產線台灣時間，不帶時區）
- `verdict` 只能是 `OK`／`NG`
- `verdict=NG` 時 `defect_type` 必填且需為合法值；`OK` 時必須空白
- 跟資料庫已存在的唯一鍵重複時略過（算「重複」而非錯誤）

匯入結果回傳：總列數、成功數、重複數、錯誤清單（第幾列、原因）。

## 5. 功能與 API

| # | 功能 | API |
|---|---|---|
| F1 | 匯入 CSV | `POST /api/batches`（multipart 上傳）→ 匯入結果 |
| F2 | 匯入紀錄 | `GET /api/batches` |
| F3 | 查詢檢測結果 | `GET /api/results?from&to&machine&verdict&defectType&reviewStatus&page&pageSize` |
| F4 | 人工複判 | `PATCH /api/results/{id}/review`（body：status、seenStatus、note）；複判人員取登入身分；已複判的可以改判但要填理由，每次都寫一筆歷史（`GET /api/results/{id}/reviews`） |
| F5 | 良率統計 | `GET /api/reports/yield?from&to&groupBy=day\|machine` |
| F6 | 缺陷分佈 | `GET /api/reports/defects?from&to&machine` |
| F7 | 匯出 Excel | `GET /api/reports/yield.xlsx?from&to` → 三個工作表：良率-依日、良率-依機台、缺陷分佈 |
| F8 | 機台清單 | `GET /api/machines` |
| F9 | 瑕疵影像 | `POST/GET /api/results/{id}/images`、`GET /api/images/{id}/content`、`POST /api/images/{id}/assessment`（重新排進佇列，202）；限 NG 面板，PNG／JPEG，上限 5 MB、單邊 10,000 像素、總像素 5,000 萬；上傳限品管人員；上傳存好就回應，AI 初判由背景 worker 處理；還在排隊或別人正在初判時重新初判回 409 |
| F10 | AI 一致率 | `GET /api/reports/ai-agreement?from&to`；比較片數少於 30 時 `agreementRate` 為 null |
| F12 | AI 初判評估 | `GET /api/reports/ai-evaluation?from&to` → 依 AOI 缺陷類型的混淆矩陣（AI 真不良／疑似誤判 × 人判真不良／誤判）、AI 與人都判真不良時類型是否與 AOI 相同、信心門檻 0.5／0.7／0.9 的涵蓋率與一致率。取圖規則同 F10。每個比例帶分子分母，分母少於 30 片時比例為 null |

| F11 | 機台自動匯入 | 沒有 API：`Inbox:Path` 指定的資料夾裡，寫完的 `*.csv` 走 F1 同一套匯入，`{面板序號}[#任意].png／.jpg` 接到該序號最近一次判 NG 的面板並排進 AI 初判；處理完搬到 `processed/`（整份用不了的、不收的影像格式、檔名不合規則、0 byte、面板判 OK 的影像到 `failed/`），旁邊寫 `*.report.txt`；匯入紀錄的 Source 是 `Inbox` |

| F14 | Microsoft 登入 | `GET /api/auth/config`（不用登入）→ `{ entra: { enabled, clientId, authority } }`；`POST /api/auth/entra/nonce`（不用登入）→ `{ nonce }`，一次性、10 分鐘有效，未啟用回 404；`POST /api/auth/entra`（body：idToken）→ 跟 `/api/auth/login` 相同的回應。ID token 必須是 Entra 簽的（JWKS）、RS256、`aud` 是 `Entra:ClientId`、`iss` 是信任的租用戶（多租用戶時 `tid` 在 `Entra:AllowedTenantIds` 裡，個人帳號租用戶一律不收）、未過期（容忍 2 分鐘）、簽發不超過 10 分鐘、帶著本系統發且沒用過的 nonce、沒有 `scp`／`idtyp`／`azp`／`appid`。nonce 比對成功就作廢。任何失敗（含未啟用）回 401，訊息相同；Microsoft 連不上時 30 秒內的請求直接 401。`/api/auth/login`、`/api/auth/entra`、`/api/auth/entra/nonce` 依來源 IP 限流，三個合計每分鐘 30 次（`Auth:RateLimit:PermitPerMinute`），超過回 429；`Entra:TenantId` 只接受租用戶 GUID 或 `organizations` |

| F13 | 良率告警 | `GET /api/alerts?limit` → `{ enabled, items }`，最近的告警與送出狀態。通知以 `POST {"text": "..."}` 送到 `Alerts:WebhookUrl`，失敗重試（30 秒起加倍、最多 5 次） |

所有 API 由 Swagger（OpenAPI）文件呈現。錯誤統一回傳 RFC 7807 Problem Details。

### 前端（Vue 3）畫面
0. **登入頁**：示範帳號的帳號密碼登入；後端啟用 Entra 時多一個「使用 Microsoft 帳號登入」（MSAL 彈出視窗，回到 `/redirect.html`），讀不到設定時顯示「暫時無法使用」。登出時清掉 MSAL 的快取。
1. **匯入頁**：拖放 CSV → 顯示匯入結果與錯誤列；匯入紀錄標明來源（網頁上傳／自動匯入）。
2. **不良品清單**：篩選列＋表格＋分頁；點一筆可複判。複判視窗可上傳、檢視瑕疵影像，顯示 AI 初判的狀態（排隊中、處理中、成功、失敗，有未完成的每 3 秒重抓），並在按鈕旁顯示 AI 初判建議。
3. **報表頁**：日期區間、良率折線圖、缺陷分佈長條圖、AI 建議與人工複判一致率、AI 初判評估（混淆矩陣表、信心門檻表與片數長條圖；樣本少時只顯示片數）、最近的良率告警（規則、內容、送出狀態與次數）、匯出 Excel 按鈕。

## 6. 技術與架構

| 層 | 選擇 |
|---|---|
| 後端 | .NET 10、ASP.NET Core Web API（Controllers） |
| ORM | EF Core＋Oracle／SQL Server 官方 provider，Code-first migration |
| 資料庫 | `Database:Provider` 切換：Oracle Database Free（`gvenzl/oracle-free`，預設）或 SQL Server 2022 |
| Excel | ClosedXML |
| 測試 | xUnit |
| 前端 | Vue 3＋TypeScript＋Vite |
| 本機環境 | Docker Compose（資料庫＋API＋Nginx 前端；Oracle 與 SQL Server 各一份 compose） |

### 分層（純函式與 I/O 分開）

```
src/
  AoiTracker.Domain/        純邏輯，無 I/O：實體、列舉、CSV 列驗證、良率計算
  AoiTracker.Infrastructure/ EF Core DbContext 與模型設定（與資料庫無關）
  AoiTracker.Migrations.Oracle／.SqlServer/ 各 provider 自己的 migration
  AoiTracker.Api/           Controllers、DTO、Swagger、Excel 匯出（I/O 都在這層與 Infrastructure）
tests/
  AoiTracker.Domain.Tests/  CSV 驗證、良率計算的單元測試（不需要資料庫）
web/                        Vue 3 前端
```

- CSV 解析與驗證、良率與誤判率計算寫成**純函式**，放在 Domain，用單元測試覆蓋。
- 資料庫讀寫、檔案上傳、Excel 輸出放在外層。

## 7. 種子資料

- 3 台機台：`AOI-01`、`AOI-02`（L1）、`AOI-03`（L2）。
- 附一支產生器腳本：產生 7 天、每天每台約 500 片的 CSV，NG 率約 3～8%，放在 `samples/`，方便展示。

## 8. 完成標準（MVP）

1. `docker compose up` 後能起 Oracle＋API＋前端，Swagger 可用；改用 `compose.sqlserver.yaml` 則是 SQL Server。
2. 匯入 `samples/` 的 CSV，錯誤列有正確回報。
3. 能複判 NG 片，報表的實際良率跟著變。
4. 匯出的 Excel 打得開、數字與 API 一致。
5. Domain 單元測試全過。
6. README：情境、架構圖、怎麼跑、截圖、「以 Claude Code 輔助開發，規格見 docs/spec.md」。

## 9. 已決定

1. 前端圖表庫：**ECharts**。
2. 複判歷史：MVP 只存最後一次；後來加了 `REVIEW_EVENTS` 歷史表與改判（見 `docs/design.md`）。
3. 時區：資料庫**存 UTC**。CSV 的時間視為台灣時間（UTC+8），匯入時轉 UTC；API 回傳 UTC（ISO 8601 含 `Z`），前端顯示時轉台灣時間。報表「依日」分組以台灣日期為準。
