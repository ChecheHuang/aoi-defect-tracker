# AOI 不良品追蹤系統

[![CI](https://github.com/ChecheHuang/aoi-defect-tracker/actions/workflows/ci.yml/badge.svg)](https://github.com/ChecheHuang/aoi-defect-tracker/actions/workflows/ci.yml)

光電產線的 AOI 機台每檢測完一批面板會吐出一份 CSV。這個系統把 CSV 匯入資料庫（品管人員在網頁上傳，或機台把檔案丟進共用資料夾自動匯入），讓品保人員複判機台判成 NG 的面板（真的不良，還是誤判），再算出每天、每台機台的良率，匯出 Excel 給主管。誰在什麼時候把哪一片判成什麼，每一次都留紀錄。MES 或 ERP 可以透過 API 拿同一份資料。

後端是 C# / ASP.NET Core，資料庫可用設定切換 Oracle 或 SQL Server，前端用 Vue 3，全部用 Docker 容器執行。開發時用 Claude Code 輔助，先寫規格（[docs/spec.md](docs/spec.md)）再實作；設計決定、取捨與已知限制見 [docs/design.md](docs/design.md)。

![操作示範：品管人員登入，把 AOI 機台的 CSV 拖進匯入頁，有問題的列跳過並列出行號與原因、匯入過的列當成重複略過，匯入紀錄標明來源是網頁上傳還是自動匯入；到良率報表選 12/07～12/13，看 AOI 良率與扣掉誤判後的實際良率、缺陷分佈、各機台的良率與誤判率，再匯出 Excel](docs/images/demo.gif)

登入 → 匯入 CSV（有問題的列列出原因，匯入紀錄標明來源）→ 良率報表的兩種良率與圖表 → 匯出 Excel。資料是 `samples/` 的範例檔。

## 架構

```mermaid
flowchart LR
    Browser --> Nginx["Nginx（Vue 靜態檔）"]
    Nginx -- "/api" --> API["ASP.NET Core API"]
    MES["MES / ERP"] --> API
    Machine["AOI 機台"] -- "CSV／瑕疵影像" --> Inbox[("收件夾 volume")]
    subgraph Host["API 容器"]
        API
        InboxWorker["自動匯入（背景服務）"]
        AiWorker["AI 初判 worker（背景服務）"]
        AlertWorker["告警送出 worker（背景服務）"]
    end
    Inbox --> InboxWorker
    API -- "Database:Provider" --> Oracle[(Oracle)]
    API -- "Database:Provider" --> SQLServer[(SQL Server)]
    InboxWorker --> Oracle
    AiWorker -- "佇列在資料庫" --> Oracle
    API -- "瑕疵影像檔" --> Volume[("影像 volume")]
    AiWorker -- "影像初判（選用）" --> Gemini["Gemini API"]
    AlertWorker -- "良率告警（選用）" --> Webhook["Slack／Teams／Discord webhook"]
    Browser -- "Microsoft 登入（選用）" --> Entra["Microsoft Entra ID"]
    API -- "OIDC metadata／簽章公鑰" --> Entra
```

專案分層，相依方向由外往內：

| 專案 | 內容 |
|---|---|
| `AoiTracker.Domain` | CSV 驗證、良率計算、複判規則、Microsoft 登入的帳號與角色對應、影像格式驗證、AI 回應解析、一致率與初判評估、良率告警規則與重試排程；純函式，不碰資料庫 |
| `AoiTracker.Infrastructure` | EF Core 的 DbContext 與模型設定（與資料庫無關）、影像檔儲存介面與檔案系統實作 |
| `AoiTracker.Migrations.Oracle`／`.SqlServer` | 各 provider 自己的 migration 與套件 |
| `AoiTracker.Api` | Controller、CSV 匯入、影像上傳、報表、Excel 匯出，依設定選 provider；背景服務：收件夾自動匯入、AI 初判 worker（呼叫 Gemini）、告警送出 worker（webhook） |
| `web/` | Vue 3 前端與 Nginx 設定 |

## 功能

匯入 CSV 時每一列分開驗證，有問題的列會跳過並回報第幾行、哪裡錯，其他列照常寫入。同一片面板重複匯入會自動略過。

除了在網頁上傳，機台也可以把 CSV（以及選用的瑕疵影像）丟進共用資料夾（收件夾），API 裡的背景服務每幾秒掃一次，用同一套驗證與去重匯入，處理完搬到 `processed/`（或整份用不了時搬到 `failed/`），旁邊放一份報告（成功幾列、哪幾行錯）。有錯誤列的檔案修好原因（例如新機台建進系統）後，同一份檔案可以再丟一次補匯入，已經進去的列會被當成重複略過。機台寫到一半的檔案不會被讀：先寫成 `.tmp`／`.part` 再改名的檔案，改名後才處理；直接寫正式檔名的，要大小與修改時間連續 3 秒沒變才處理。影像檔名用面板序號（`P20261207-0003.png`，同一片多張用 `P20261207-0003#2.png`；序號規則跟 CSV 一樣，只能有英數字與 `.`、`_`、`-`），會接到那片判 NG 的面板、排進 AI 初判。BMP、TIFF 之類不收的格式、檔名不合規則的影像、0 byte 的檔案，會搬到 `failed/` 並寫原因；跟匯入無關的檔案（例如 `.txt`）不處理，留在原地。匯入紀錄會標明來源是「網頁上傳」還是「自動匯入」。

![自動匯入示範：機台把 aoi-20261214.csv 放進收件夾，重新整理匯入頁後多了一筆來源「自動匯入」、1500 列全部匯入；機台接著放入 P20261214-03-0035.png，影像依檔名接到那片刮傷的 NG 面板，複判視窗顯示 AI 初判處理中，幾秒後出現「真不良（疑似刮傷）」的建議](docs/images/auto-import.gif)

機台放檔 → 匯入紀錄出現「自動匯入」→ 影像依檔名接到 NG 面板、排進背景 AI 初判。機台放檔在畫面外進行（`docker compose cp`），等待時間已縮短；12/14 的 CSV 是用 `scripts/GenerateSamples.cs` 產生的另一週資料。

複判成誤判的面板會被算回良品，所以報表裡有兩種良率：機台判定的 AOI 良率，以及扣掉誤判後的實際良率。判錯了可以改判，但要填理由；每一次複判與改判（誰、何時、從什麼改成什麼、備註）都新增一筆歷史，只增不改。

要登入才能用，角色有兩種：

| 角色 | 查詢、報表、匯出、看複判歷史與瑕疵影像 | 匯入 CSV、上傳瑕疵影像、複判與改判 |
|---|:---:|:---:|
| 檢視者（示範帳號 `viewer`） | ✓ | |
| 品管人員（示範帳號 `qa`、`qa2`） | ✓ | ✓ |

示範帳號的密碼是 `demo-帳號`（例如 `demo-qa`），寫在 migration 的種子資料裡，是公開的；真的要用之前要換掉。複判人員一律取登入身分，不能自己填名字。設定了 Microsoft Entra ID 的話，登入頁會多一個「使用 Microsoft 帳號登入」，見〈[單一登入（選用）](#單一登入選用)〉。

![複判示範：結果頁篩出 NG、待複判的面板，判成誤判；改判成真不良時一定要填理由，歷史表多出一筆；兩人同時複判同一片時，後送出的人看到「這片面板剛被其他人複判過，請重新查詢」](docs/images/review.gif)

複判 → 改判要填理由 → 歷史紀錄 → 兩人同時複判同一片，後送出的人收到 409。另一個人的操作在畫面外的另一個視窗。

品管人員可以替 NG 面板上傳瑕疵影像（PNG 或 JPEG，上限 5 MB），系統請 Gemini 視覺模型給一個初判建議：疑似哪種缺陷、像真不良還是誤判、信心多少、為什麼。上傳存好就回應，初判在背景排隊（排隊中 → 處理中 → 成功／失敗），畫面每 3 秒重抓一次，結果出來就顯示。**AI 只給建議，不會改複判結果**：複判畫面上把建議放在按鈕旁邊對照，最後按哪個由人決定。建議與人的判定都留著，良率報表會算 AI 建議與人工複判的一致率。沒設定 `GEMINI_API_KEY` 時影像照樣能上傳、檢視，只是沒有建議；模型呼叫失敗會記下原因，可以按「重新初判」。

![AI 初判示範：打開一片 AOI 判成色不均的 NG 面板，上傳瑕疵影像後馬上顯示「AI 初判排隊中」，接著變成「處理中」，畫面自動更新後出現「疑似誤判」、信心與理由；建議放在複判按鈕旁對照，人填備註判誤判；最後在良率報表看到 AI 建議與人工複判的一致率（2 / 2 片）](docs/images/ai-assessment.gif)

上傳瑕疵影像 → 背景排隊（排隊中 → 處理中）→ 畫面自動更新出 AI 建議 → 對照建議由人判定 → 報表的 AI 一致率。等待時間已縮短；影像是 `samples/images/` 的合成圖。

良率報表另有「AI 初判評估」：依 AOI 判的缺陷類型，列出 AI 建議與人工最終判定的混淆矩陣（真不良／疑似誤判 × 人判真不良／誤判）、AI 猜的缺陷類型跟機台一不一樣，以及信心門檻 0.5、0.7、0.9 下各有幾片達到門檻（涵蓋率）、其中幾片跟人一致。這張表是用來決定「信心多高的建議可以拿來參考」。分母不到 30 片時只顯示「幾片裡幾片」，不算百分比：3 片裡 2 片寫成 66.67% 看起來很精確，其實多一片就差很多。

### 良率異常告警

匯入完成後（網頁上傳與自動匯入都算）與每次複判後，系統檢查有變動的「機台 × 台灣日期」，符合規則就用 webhook 送一則通知：

| 規則 | 條件（預設門檻，可用 `Alerts:*` 設定） |
|---|---|
| 實際良率過低 | 當天至少 100 片（`MinPanels`），實際良率低於 92%（`MinActualYield`）。待複判的 NG 暫算不良，所以剛匯入時等於 AOI 良率 |
| 誤判率突然升高 | 當天與前 7 天（`BaselineDays`，不含當天）都至少有 10 片已複判（`MinReviewed`），當天誤判率比前 7 天高出 30 個百分點以上（`FalseCallRateIncrease`）。誤判率 = 人工複判為誤判的片數 ÷ 已複判片數，突然升高通常代表 AOI 過判、機台設定該檢查 |

同一個事件（規則、機台、日期）只通知一次，記在 `YIELD_ALERTS`。匯入只負責把事件寫進資料表，背景 worker 才負責送：webhook 失敗會記下原因、隔 30 秒、1 分、2 分…重試，最多 5 次；回 4xx（408、429 除外）代表對方拒收，直接放棄不重試；匯入不會因此變慢或失敗。報表頁在各機台表格上方有「最近的良率告警」，看得到每則送了幾次、送成功沒。沒設定 `ALERT_WEBHOOK_URL` 時整個功能停用，其他功能照常。

送出的內容是 `{"text": "【良率告警】AOI-03 2026-12-08 實際良率 90.20%（500 片，待複判 49 片暫算不良），低於門檻 92.00%"}`，可以直接接：

- **Slack**：建一個 Incoming Webhook，把網址填進 `ALERT_WEBHOOK_URL`。
- **Discord**：頻道設定 → 整合 → Webhook，複製網址後在結尾加上 `/slack`（Discord 的 Slack 相容端點才吃 `text` 欄位）。
- **Teams**：用 Workflows（Power Automate）的「收到 webhook 要求時張貼到頻道」，在流程裡把要求內容的 `text` 欄位放進訊息；Workflows 的範本預設吃的是 Adaptive Card 格式，所以要改流程，或在中間放一個轉格式的小服務。

webhook 網址本身就是密鑰（Slack 的密鑰在路徑裡），只放在 `.env`，不要 commit；API 也不會把它寫進 log（送 webhook 的 HttpClient 關掉了請求 log）。

![報表與告警示範：良率報表選 12/07～12/13，AI 初判評估列出色不均 2 片的 AI 建議 × 人工判定、一致 2 / 2 片，信心門檻 0.5、0.7、0.9 的涵蓋與一致都是 2 / 2 片，旁邊是長條圖；最近的良率告警列出每則的送出次數；機台放進 12/15 的 CSV 後，列表多出一則「AOI-03 2026-12-15 實際良率 90.20%」已送出 1 次；最後是本機假接收端的 log 收到同一則通知](docs/images/ai-evaluation.gif)

AI 初判評估（混淆矩陣、信心門檻表與長條圖）→ 最近的良率告警 → 機台放檔觸發告警 → 假接收端收到通知。目前只有 2 片已複判且有 AI 建議，所以只顯示「2 / 2 片」：不到 30 片不算百分比是刻意的設計。機台放檔在畫面外進行，等待時間已縮短；告警送到 `webhook-demo` 的假接收端，最後一段是它的 `docker compose logs` 輸出，沒有送到外部服務。

## 實作上的幾個決定

CSV 驗證、良率計算和複判規則放在 `AoiTracker.Domain`，這一層不碰資料庫也不讀檔，所以單元測試不用 mock。測試時還抓到一個問題：`Enum.TryParse("2")` 會把數字當成合法的缺陷類型，後來改成只認名稱。

時間在資料庫裡一律存 UTC。CSV 的時間是產線的台灣時間，匯入時轉換；報表依日統計時用台灣日期分組，不然台灣凌晨 0 到 8 點的資料會被算到前一天。

報表在資料庫裡彙總：依（台灣日期、機台、判定、缺陷、複判狀態）`GROUP BY` 計數，只傳回幾十列，良率公式再交給 Domain 計算。最早的版本是把每片面板的明細都拉回 API 再算，一週一萬片還好，產線一天幾十萬片時，記憶體和傳輸量都會跟著漲。台灣日期在 SQL 裡算，EF Core 在 Oracle 實際產生的是 `TRUNC("i"."InspectedAtUtc" + NUMTODSINTERVAL(CAST(8.0E0d AS BINARY_DOUBLE),'HOUR'))`。

索引是量過才加的：在 Oracle 與 SQL Server 各灌 100 萬筆（60 天、3 台機台），從 API 實際送出的 SQL 看執行計畫。原本報表在 Oracle 是全表掃描、清單預設畫面要回表再排序；換成兩個複合索引、把清單排序的第二個鍵改成跟時間同方向之後，預設畫面讀取量少了 97% 以上（Oracle 11～12 ms → 3 ms，SQL Server 53～73 ms → 3.5～16 ms），Oracle 的 7 天報表 52～55 ms → 37 ms。代價是 Oracle 寫入每列慢約 0.08 ms；SQL Server 的報表讀取量降到五分之一，時間卻變慢約 8%～27%，30 天的色不均清單也慢了 12%～32%。數字、執行計畫重點與取捨見 [docs/design.md〈資料庫效能〉](docs/design.md#資料庫效能)。

Oracle 的 `IN` 最多只能放 1000 個值，所以查重複資料時要分批。另外，Oracle 的 `TIMESTAMP` 與 SQL Server 的 `datetime2` 讀回來都不帶時區（`DateTimeKind.Unspecified`），要用 EF Core 的 ValueConverter 補上 UTC，不然 API 回傳的時間會少掉結尾的 `Z`。

兩個品保人員可能同時打開同一片 NG 複判，這裡有兩道檢查。第一道：前端送出時帶上「我畫面上看到的狀態」（`seenStatus`），後端發現跟資料庫現況不同就回 409。這是開放改判之後才需要的——以前「只有待複判才能判」會順便擋掉後送出的人，現在不擋的話，他只要填了理由，就會在不知情的情況下把前一個人的判斷改掉。第二道：`ReviewStatus` 設成 EF Core 的併發權杖，UPDATE 會多帶 `WHERE "ReviewStatus" = 讀出來時的值`，擋的是「讀出來檢查完、還沒寫回去」那一小段時間。兩種情況都回 409 請他重新查詢。用樂觀鎖而不是 `SELECT ... FOR UPDATE`，是因為同一片被兩個人同時複判的機率很低，不值得每次都鎖列。

複判歷史另外存一張只增不改的表，結果那一列仍然只留「目前」的狀態：查詢與報表不必每次去算歷史，歷史表只在追查時讀。狀態更新與歷史新增在同一次 `SaveChanges`，也就是同一個交易，不會只成功一半。

瑕疵影像檔放在 Docker volume，資料庫只存中繼資料（儲存鍵、大小、SHA-256、內容類型、上傳者、時間）。儲存只透過 `IImageStore` 介面，之後換成 S3 或 Azure Blob 只要換實作。格式看檔案開頭的簽章、不看檔名或瀏覽器給的 Content-Type，長寬也從檔頭讀出來檢查上限（擋解壓縮後幾億像素的圖）；檔名由系統產生（年/月/隨機 GUID），完全不用上傳時的檔名，存檔前再檢查路徑一定落在根目錄底下。影像要登入才能看，回應帶 `X-Content-Type-Options: nosniff` 與 `Content-Security-Policy: sandbox`，就算有人塞了偽裝成圖片的網頁也不會被執行。

Gemini 直接用 HTTP 呼叫 REST API，沒有另外裝 SDK，回應指定成 JSON schema，缺陷類型只能是系統既有的五種。模型的回應當成外部輸入處理：Domain 驗證格式，不合格就把這次初判記成失敗；畫面只顯示概括的失敗原因，服務端的錯誤原文只寫 log。已經拿到建議的影像不再重跑，同一張圖的建議固定下來，一致率才有意義。

AI 初判是背景佇列，佇列就是影像資料表本身：上傳時狀態記成「排隊中」，背景 worker 一次取一張、先把狀態搶成「處理中」再呼叫模型，結果寫回同一列。狀態與時間是 EF Core 的併發權杖，worker 取走、人按「重新初判」、結果寫回，三種寫入都帶著「讀出來時的狀態」當條件，同時動手只有一個成功。狀態存在資料庫而不是記憶體佇列，程序重啟後排隊中的照樣會被處理；在等模型時重啟、停在處理中的，超過 60 秒（模型逾時的兩倍）worker 會自動接手。上傳不再等模型，模型慢或掛掉都不會拖住請求，也不必擔心 Nginx 的 60 秒逾時。

Microsoft 帳號登入時，前端（MSAL）拿到的 ID token 只用來換一次本系統的 token，之後呼叫 API 都用本系統的 token，跟帳號密碼登入走同一條路：授權規則、複判人員、token 效期都不用分兩套。後端自己驗 ID token 的簽章（從 Entra 的 OIDC metadata 抓公鑰，快取並跟著金鑰輪替，簽章金鑰本身也要屬於這個 issuer；Microsoft 連不上時冷卻 30 秒，不讓每個請求都去等逾時）、`iss`、`aud`、效期、只收 RS256，還要帶著後端發的一次性 nonce，access token 拿來冒充、同一張 ID token 換第二次都會被擋下。帳號與角色以 Entra 的 `oid`＋`tid` 與 App Roles 對應，不用 email、UPN：那些會改名、會被回收給新人，來賓帳號的 email 是對方組織填的值，都不能拿來做授權。

授權預設全部要登入（fallback policy），要公開的端點才個別標記；新增端點時忘了標，結果是「要登入」而不是「變成公開」。

## 技術

.NET 10、ASP.NET Core Web API、EF Core 10（Oracle 或 SQL Server，用設定切換）、Oracle Database 23ai Free／SQL Server 2022、ClosedXML、xUnit，瑕疵影像初判用 Google Gemini（`gemini-3.5-flash-lite`，可用 `Gemini:Model` 換）。前端是 Vue 3 + TypeScript + Vite，圖表用 ECharts，Microsoft 登入用 MSAL.js（`@azure/msal-browser`）。本機環境用 Docker Compose。

## 執行

只需要 Docker，不用另外裝 .NET SDK 或 Node.js：

```bash
cp .env.example .env          # 把 change-me 都改掉：資料庫密碼，以及簽登入 token 用的 AUTH_SIGNING_KEY（至少 32 個字元）
                              # 要 AI 初判的話再填 GEMINI_API_KEY（不填也能跑）
docker compose up -d --build  # Oracle + API + 前端（Nginx），第一次會自動建資料表
# 網頁:    http://localhost:8080（示範帳號 qa／demo-qa）
# Swagger: http://localhost:5080/swagger
# 健康檢查: /healthz/live（程序活著）、/healthz/ready（連得上資料庫）
```

模擬機台自動匯入：收件夾是 `inbox-data` 這個 volume（容器裡的 `/data/inbox`），用 `docker compose cp` 把範例檔丟進去，幾秒後就會出現在匯入頁的紀錄（來源「自動匯入」）：

```bash
docker compose cp samples/aoi-20261207.csv api:/data/inbox/
docker compose cp samples/images/scratch.png api:/data/inbox/P20261207-0012.png   # 影像檔名是面板序號，要是判 NG 的那片（多張用 P20261207-0012#2.png）
docker compose exec api ls /data/inbox/processed /data/inbox/failed            # 處理完的檔案與報告（*.report.txt）
```

機台端要避免被讀到寫一半的檔案，可以先寫 `xxx.csv.tmp` 再改名成 `xxx.csv`。收件夾的路徑用 `Inbox:Path` 設定，沒設定就不啟用自動匯入。

在本機看良率告警，不用送到外部服務：`webhook-demo` 這個 profile 會多起一個假的接收端（`scripts/webhook-receiver.py`，只把收到的內容印在 log）。在空的資料庫匯入 `samples/` 的範例檔，AOI-03 有 4 天低於 92%，就會看到 4 則通知：

```bash
# .env 加一行：ALERT_WEBHOOK_URL=http://webhook-receiver:8080/aoi
#（Git Bash 也可以不改 .env，在指令前面加 ALERT_WEBHOOK_URL=...；PowerShell 用 $env:ALERT_WEBHOOK_URL="..." 先設好）
docker compose --profile webhook-demo up -d
docker compose cp samples/aoi-20261208.csv api:/data/inbox/
docker compose logs -f webhook-receiver
# webhook-receiver-1  | 收到 webhook /aoi：'【良率告警】AOI-03 2026-12-08 實際良率 90.20%（500 片，待複判 49 片暫算不良），低於門檻 92.00%'
```

已經匯入過的範例檔不會再觸發（資料都是重複列）；要再看一次可以用 `scripts/GenerateSamples.cs` 產生別的日期。不想用 Docker 起接收端的話，也可以把 `ALERT_WEBHOOK_URL` 設成 [webhook.site](https://webhook.site) 給的網址，在網頁上看收到的內容（會送到外部服務，示範完記得清掉）。

Nginx 提供 Vue build 的靜態檔，並把 `/api` 轉發給 API 容器。要改前端的話可以另外跑開發伺服器（需要 Node.js 和 pnpm）：

```bash
cd web && pnpm install && pnpm dev
# http://localhost:5173
```

`samples/` 裡有 7 天、3 台機台的範例 CSV，在匯入頁拖進去就能看到報表。這些檔案是用 `scripts/GenerateSamples.cs` 產生的：

```bash
dotnet run scripts/GenerateSamples.cs -- samples 2026-12-13
```

`samples/images/` 有合成的面板瑕疵影像（刮痕、亮點、異物、Mura，另有一張沒有缺陷的模擬誤判），在複判視窗按「上傳影像」選一張就能看到 AI 建議。影像是用程式畫的灰階 PNG，不是真實產線照片：

```bash
dotnet run scripts/GenerateDefectImages.cs -- samples/images
```

## 單一登入（選用）

可以接 Microsoft Entra ID（原 Azure AD），讓公司帳號直接登入；示範帳號照常可用。沒設定 `ENTRA_CLIENT_ID` 時，登入頁不顯示 Microsoft 登入按鈕，`GET /api/auth/config` 回 `"enabled": false`，`POST /api/auth/entra` 一律 401。

流程：登入頁先向後端拿一個一次性的 nonce（`POST /api/auth/entra/nonce`）→ 按「使用 Microsoft 帳號登入」，MSAL 開彈出視窗（授權碼流程＋PKCE），把 nonce 帶去 Entra → 拿到 ID token（裡面有同一個 nonce）→ `POST /api/auth/entra` → 後端驗證、作廢 nonce 後回本系統的 token（跟帳號密碼登入的回應一樣）。第一次登入自動建帳號，預設是檢視者；token 裡有 App Role `AOI.QA` 的人是品管人員。角色每次登入都以 Entra 為準：在 Entra 拿掉 App Role，下次登入就降回檢視者。登出時連 MSAL 在這個分頁留下的快取一起清掉。

**在 Entra 系統管理中心要做的設定**

1. 「應用程式註冊」→ 新增註冊。支援的帳戶類型選「僅限此組織目錄中的帳戶」（單一租用戶）。
2. 「驗證」→ 新增平台 →「單一頁面應用程式（SPA）」，Redirect URI 填 `http://localhost:8080/redirect.html`（本機 Docker）；用 Vite 開發伺服器的話再加 `http://localhost:5173/redirect.html`，正式環境是 `https://<網域>/redirect.html`。不用勾「存取權杖」或「識別碼權杖」（那是舊的隱含流程）。
3. 「應用程式角色」→ 建立應用程式角色：顯示名稱「品管人員」、允許的成員類型「使用者/群組」、值 `AOI.QA`。
4. 「企業應用程式」→ 找到同一個應用程式 →「使用者和群組」，把品管人員（或品保課的群組）指派到 `AOI.QA` 角色。沒指派角色的人登得進來，但只是檢視者；要完全擋掉沒指派的人，在「內容」把「需要指派」設成是。
5. 把「概觀」的「應用程式（用戶端）識別碼」與「目錄（租用戶）識別碼」填進 `.env`：

```bash
ENTRA_CLIENT_ID=<應用程式（用戶端）識別碼>
ENTRA_TENANT_ID=<目錄（租用戶）識別碼>
# 選填：App Role → 本系統角色，逗號分隔；預設 AOI.QA=Qa
ENTRA_ROLE_MAP=AOI.QA=Qa
# 選填：沒辦法指派 App Role 的少數例外，用使用者的「物件識別碼」（oid）指定角色；App Role 優先
ENTRA_OBJECT_ID_ROLES=<oid>=Qa
```

不需要 client secret：前端是公開用戶端（PKCE），後端只用 Entra 公開的金鑰驗簽章。

多個租用戶（例如集團裡幾家子公司各有租用戶）時，`ENTRA_TENANT_ID=organizations`（不支援 `common`：它還會收 Microsoft 個人帳號），並在 `ENTRA_ALLOWED_TENANT_IDS` 用逗號列出允許的租用戶 ID。**這份清單是必填的**：任何人都能免費自建一個 Entra 租用戶，`organizations` 不加限制等於誰都能登入，而且對方的管理員還能替自己指派 `AOI.QA` 變成品管人員；沒列清單的話 API 不會啟動。角色也只採信自己公司的租用戶：`ENTRA_HOME_TENANT_ID` 填自己的租用戶 ID（要在清單裡），只有這個租用戶的人看 App Roles 與 `ENTRA_OBJECT_ID_ROLES`；其他允許的租用戶就算帶著 `AOI.QA` 也一律是檢視者，因為那個角色是對方的管理員指派的。沒填 `ENTRA_HOME_TENANT_ID` 時，多租用戶模式下所有人都是檢視者。單一租用戶不用填，主租用戶就是 `ENTRA_TENANT_ID`。Microsoft 個人帳號（outlook.com 等）共用的租用戶 `9188040d-6c67-4c5b-b112-36a304b66dad` 也是任何人都能申請，不能列進清單（列了 API 不會啟動），`ENTRA_TENANT_ID` 也不能填 `common`、`consumers`。

設定改完 `docker compose up -d` 重建 API 容器就生效（前端不用重建：client id 與 authority 是從 `GET /api/auth/config` 讀的）。`ENTRA_CLIENT_ID` 寫成大寫或前後有空白沒關係，會正規化成小寫 GUID 再比對 `aud`。有填、其他欄位不對（不是 GUID、角色對照表寫錯、oid 對照表寫成 email）時 API 啟動失敗，log 會列出是哪個欄位。登入頁讀不到 `/api/auth/config`（API 5xx 或連不上）時會顯示「Microsoft 帳號登入暫時無法使用」，不會默默把按鈕藏起來。

**怎麼測**

登入端點（`/api/auth/login`、`/api/auth/entra`、`/api/auth/entra/nonce`）依來源 IP 限流，三個合計每分鐘 30 次（`Auth:RateLimit:PermitPerMinute`），超過回 429 並帶 `Retry-After`。在 Nginx 後面時，來源 IP 取自 `X-Forwarded-For`，但只相信 `ReverseProxy:KnownNetworks`（compose 預設是 Docker 的私有網段）送來的標頭、只取 Nginx 附加的最後一個位址；使用者自己帶的 `X-Forwarded-For` 換不到新的額度。所以 API 的埠號（5080）不要對外開放，只讓 Nginx 連；compose 也把 API 與資料庫的埠號（5080、1521／1433）只綁在 `127.0.0.1`，同一個區網的其他電腦連不到。

正式環境前面還有一層 Caddy（Caddy → web 容器的 Nginx → API）時，要設 `REVERSE_PROXY_FORWARD_LIMIT=2`（`ReverseProxy:ForwardLimit`）。Caddy 預設不相信使用者帶來的 `X-Forwarded-For`，整個換成它看到的真正來源，Nginx 再把 Caddy 的位址附加在後面；只取最後一個的話，全站都會算成 Caddy 一個 IP，任何人連打 30 次錯密碼就能讓所有人一分鐘登不進來。設 2 時，ASP.NET Core 從右往左最多取兩個，而且每往左一步，目前這個來源（Nginx、Caddy）都要在信任網段裡才繼續，所以拿到的是 Caddy 替使用者填的位址。不要設得比實際層數多：多出來的那一層就是使用者自己寫的值，只要連線來源在信任網段（例如在主機上直接連 web 容器的 `127.0.0.1:8080`，Docker 會把來源換成閘道 IP，它也在私有網段裡），就能每次換一個假位址拿新的額度。本機開發沒有 Caddy，維持預設 1。

- 沒有 Entra 租用戶也能測後端：`dotnet test --filter EntraApiTests` 用本地產生的 RSA 金鑰簽假的 ID token，OIDC metadata 換成固定的設定、或用假的 HTTP 端點餵給真的 `ConfigurationManager`，不會連 Microsoft。涵蓋正確登入、錯 `aud`、錯 `iss`、別的租用戶、個人帳號租用戶、多租用戶的允許清單內外、過期、簽發超過 10 分鐘、簽章錯、竄改內容、`alg: none`、alg confusion（拿公鑰 PEM 當 HS256 密鑰簽）、access token 冒充（`scp`、`idtyp`、`azp`、`appid`）、簽章金鑰屬於別的租用戶、沒有 nonce、偽造或過期的 nonce、同一張 token 換兩次、驗證失敗不會作廢 nonce、ClientId 大小寫與空白、亂填 `kid`、Microsoft 連不上、未啟用、設定錯誤時啟動失敗、第一次登入建帳號、再次登入沿用、App Role 與 oid 的角色對應與降級、多租用戶時其他租用戶的 `AOI.QA` 不採信、同時第一次登入、有 Microsoft 帳號時 migration 回滾再升級、登入限流（含 Nginx 後面的 `X-Forwarded-For`、Caddy → Nginx 兩層、層數設太多與設定錯誤時啟動失敗）；`ForwardedHeadersTests` 直接跑 ASP.NET Core 的 `ForwardedHeadersMiddleware`，確認從右往左、`ForwardLimit` 與信任網段的實際行為。
- 有租用戶的話：照上面設定後用 `http://localhost:8080` 登入，`/api/auth/me` 的 `username` 是 `entra-<oid>`；在企業應用程式把自己指派到 `AOI.QA`，登出再登入就看得到匯入頁。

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
dotnet user-secrets set "Auth:SigningKey" "<至少 32 個字元的隨機字串>" --project src/AoiTracker.Api
dotnet tool restore
dotnet ef database update --project src/AoiTracker.Migrations.Oracle --startup-project src/AoiTracker.Api
dotnet run --project src/AoiTracker.Api --urls http://localhost:5080
```

測試：`dotnet test`。`AoiTracker.Api.Tests` 用 Testcontainers 啟動真的資料庫容器，所以需要 Docker。預設用 SQL Server；設環境變數 `AOI_TEST_DATABASE=Oracle` 就改用 Oracle 跑同一套測試（第一次要下載約 6.5GB 的映像）。Gemini 在測試裡換成假的 HTTP handler，不會打真的 API。

## CI

`.github/workflows/ci.yml` 在 push 與 PR 時執行：

| Job | 做什麼 |
|---|---|
| `dotnet` | build、跑全部測試；整合測試在 SQL Server 與 Oracle 各跑一次 |
| `sqlserver` | 啟動 SQL Server 服務容器，套 migration，登入後匯入範例 CSV 並檢查報表內容；沒帶 token 要回 401 |
| `docker-image` | 前兩個 job 都過才建置 API 與前端 image；push 到 main 時推到 `ghcr.io` |

## API

除了登入（`/api/auth/login`、`/api/auth/config`、`/api/auth/entra`、`/api/auth/entra/nonce`）與健康檢查，其他端點都要帶 `Authorization: Bearer <token>`。

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/auth/login` | 帳號密碼換 token（8 小時有效）；登入端點依 IP 限流，超過回 429 |
| GET | `/api/auth/me` | 目前登入的人與角色 |
| GET | `/api/auth/config` | 登入頁用的設定：Microsoft 登入有沒有啟用、MSAL 的 client id 與 authority；不用登入 |
| POST | `/api/auth/entra/nonce` | 一次性的 nonce（10 分鐘內有效），給 MSAL 帶去 Entra；不用登入；未啟用回 404 |
| POST | `/api/auth/entra` | Entra 的 ID token 換本系統的 token（body：`idToken`）；第一次登入自動建帳號；任何驗證失敗（含未啟用、nonce 用過）都回 401、訊息相同 |
| POST | `/api/batches` | 上傳 CSV（上限 5 MB）；限品管人員；與別人同時匯入重疊的資料回 409 |
| GET | `/api/batches` | 匯入紀錄，含來源（`Upload` 網頁上傳／`Inbox` 自動匯入） |
| GET | `/api/results` | 查詢檢測結果，`from`、`to` 是台灣日期 |
| PATCH | `/api/results/{id}/review` | 複判或改判（body：`status`、`seenStatus`、`note`）；限品管人員；`seenStatus` 與現況不符回 409 |
| GET | `/api/results/{id}/reviews` | 這一片的複判歷史，由舊到新 |
| GET | `/api/reports/yield` | 良率，`groupBy=Day` 或 `Machine` |
| GET | `/api/reports/defects` | 缺陷分佈 |
| GET | `/api/reports/yield.xlsx` | 匯出 Excel |
| POST | `/api/results/{id}/images` | 上傳瑕疵影像（PNG／JPEG，上限 5 MB），AI 初判排進背景佇列；限品管人員；只限 NG 面板 |
| GET | `/api/results/{id}/images` | 這一片的瑕疵影像與 AI 初判 |
| GET | `/api/images/{id}/content` | 影像檔本身 |
| POST | `/api/images/{id}/assessment` | 重新排進 AI 初判佇列，回 202（上次失敗、當時沒設定金鑰、或處理中超過一分鐘）；限品管人員；還在排隊或別人正在初判回 409 |
| GET | `/api/reports/ai-agreement` | AI 建議與人工複判的一致率 |
| GET | `/api/reports/ai-evaluation` | AI 初判評估：依缺陷類型的混淆矩陣、類型是否一致、信心門檻 0.5／0.7／0.9 的涵蓋率與一致率；分母不到 30 片時 `rate` 是 null |
| GET | `/api/alerts` | 最近的良率告警與送出狀態（`limit` 預設 20）；`enabled` 表示有沒有設定 webhook |
| GET | `/api/machines` | 機台清單 |
| GET | `/healthz/live`、`/healthz/ready` | 健康檢查（ready 會確認資料庫），不用登入 |

錯誤回傳 RFC 7807 Problem Details。

## 還沒做

帳號管理畫面、部署到雲端、多個 API 實例同時跑（目前背景服務假設只有一個實例，取捨見 [design.md〈多個 API 實例〉](docs/design.md#多個-api-實例)）、收件夾改接 SFTP／網路磁碟並用 `SKIP LOCKED` 或訊息佇列分工。另外想做一版 WinForms，模擬舊系統再遷移到 Web 的過程。
