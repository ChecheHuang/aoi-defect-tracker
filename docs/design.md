# 設計說明

這份文件說明系統怎麼運作、每個主要決定的理由與代價，以及目前已知的限制。規格見 [`spec.md`](spec.md)，使用方式見 [README](../README.md)。

## 要解決的問題

AOI 機台每檢測完一批面板輸出一份 CSV。品保人員要把它匯入、複判機台判成 NG 的面板（真不良或誤判）、看每天每台機台的良率，並把報表交給主管；MES／ERP 也要能用 API 拿同一份資料。

## 整體流程

```
匯入：CSV（網頁上傳，或收件夾背景服務讀到寫完的檔案）→ 逐列驗證（Domain）→ 去重 → 寫入（一個交易）→ 收件夾的檔案搬到 processed／failed、旁邊寫報告
複判：NG 片 → 檢查看到的狀態是否過期 → 驗證複判內容 → 狀態轉換＋新增一筆歷史 → 同一個交易寫入（UPDATE 帶併發條件）
報表：資料庫 GROUP BY → 幾十列 bucket → 良率公式（Domain）→ JSON／Excel
影像：上傳（或收件夾裡以面板序號命名的影像）→ 依檔案簽章驗證格式與大小（Domain）→ 寫檔（volume）→ 寫中繼資料、狀態「排隊中」→ 回應
AI 初判 worker：取最早排隊的一張、搶成「處理中」（併發權杖）→ 呼叫 Gemini → 解析建議（Domain）→ 記在影像上（成功、失敗或沒設定金鑰）
```

程式分層依「有沒有 I/O」切開：

| 專案 | 內容 | I/O |
|---|---|---|
| `AoiTracker.Domain` | CSV 列驗證、良率計算、複判規則、台灣時間換算、影像格式驗證、AI 回應解析、AI 一致率與初判評估 | 無，全部是純函式 |
| `AoiTracker.Infrastructure` | DbContext、模型設定、影像檔儲存（`IImageStore`＋檔案系統實作） | 資料庫、檔案 |
| `AoiTracker.Migrations.*` | 各 provider 的 migration | — |
| `AoiTracker.Api` | Controller、匯入與影像上傳編排、報表查詢、Excel；背景服務：收件夾自動匯入（檔名規則與「寫完了沒」的判斷是純函式）、AI 初判 worker（呼叫 Gemini） | HTTP＋資料庫＋檔案＋外部 API |

好處是規則類的測試（63 個）不用資料庫也不用 mock；需要真資料庫的行為（60 個整合測試）用 Testcontainers 起真的資料庫，SQL Server 與 Oracle 各跑一次。

## 主要設計決定

| 決定 | 理由 | 代價 |
|---|---|---|
| 每列 CSV 獨立驗證，錯的列略過並回報行號與原因 | 一份檔案有幾列壞資料不該整份退回，品保拿到錯誤清單可以去修來源 | 使用者要自己看錯誤清單，不會被硬擋 |
| 缺陷類型只認名稱，不用 `Enum.TryParse` | `TryParse("2")` 會把數字當合法值，髒資料會悄悄進資料庫 | 機台若輸出數字代碼要先轉換 |
| 資料庫存 UTC，CSV 當台灣時間（固定 +8）轉入 | 時間一律有單一標準；台灣沒有夏令時間，固定位移不會錯 | 若之後有別的時區的廠區，這個常數要改成每台機台的設定 |
| 報表「依日」用台灣日期分組，在 SQL 裡 `+8 小時` 再取日期 | 不然台灣凌晨 0～8 點的資料會算到前一天 | Oracle 與 SQL Server 的 SQL 翻譯不同，要兩邊都測（Oracle 實際產生的是 `TRUNC("i"."InspectedAtUtc" + NUMTODSINTERVAL(CAST(8.0E0d AS BINARY_DOUBLE),'HOUR'))`，取自 API 的 EF Core SQL log） |
| 報表在資料庫 `GROUP BY` 彙總，只傳回幾十列 | 明細拉回 API 再算，產線一天幾十萬片時記憶體與傳輸量會跟著漲 | 良率公式與資料庫分開，需要多維度時要改 GROUP BY 欄位 |
| 良率公式在 Domain，輸入是 bucket 而不是明細 | 公式可以純函式測試；資料庫只負責數數 | bucket 的維度固定，新增維度要同時改兩邊 |
| 結果列只留目前的複判狀態，每一次複判另外寫進只增不改的 `REVIEW_EVENTS` | 查詢與報表不必每次去算歷史；判錯可以更正，又查得到誰在什麼時候改過什麼 | 同一件事存兩處，靠「同一個交易寫入」保持一致；舊資料要在 migration 補歷史 |
| 改判必須填理由；結果與目前相同不算一次複判 | 推翻先前判斷要留下原因，之後追查才看得懂；不產生沒有意義的歷史 | 第一次複判仍可不填備註 |
| 複判請求要帶 `seenStatus`，與現況不符回 409 | 開放改判後，「只有待複判才能判」不再順便擋住後送出的人，不檢查就會後蓋前 | 前端要多帶一個欄位；A→B→A 這種繞一圈回原狀態的情況分不出來（判斷仍是針對同一個狀態，影響小） |
| `ReviewStatus` 當 EF Core 併發權杖（樂觀鎖） | 擋「讀出來檢查完、還沒寫回去」那一小段時間；同一片被兩人同時複判機率低，不值得每次鎖列 | 衝突時要使用者重新查詢 |
| JWT 登入，授權預設全部要登入，匯入與複判限品管人員 | 複判人員由登入身分帶入，不能冒名；忘了標權限的新端點預設是關的 | token 8 小時內無法撤銷；角色寫在 token 裡，改角色要等重新登入 |
| 密碼雜湊用 ASP.NET Core Identity 的 `PasswordHasher`，沒有引入整套 Identity | 不自己寫密碼雜湊；只需要兩種角色與幾個帳號，整套 Identity 的資料表與管理功能用不到 | 沒有鎖定、重設密碼、帳號管理 |
| 用 `Database:Provider` 切換 Oracle／SQL Server，migration 分專案 | 同一份程式能在兩種資料庫跑；各 provider 的 migration 與套件不互相污染 | 新增 migration 要兩邊各跑一次 |
| 預設字串存列舉（`Ng`、`Scratch`） | 直接查表就看得懂 | 比整數佔空間 |
| 影像檔放 Docker volume，資料庫只存中繼資料（儲存鍵、大小、SHA-256、內容類型、上傳者、時間） | 資料庫不被大型 BLOB 撐大，備份與查詢都輕；儲存只經過 `IImageStore`，換 S3／Azure Blob 只換實作 | 資料庫與檔案是兩個地方，備份要一起做；兩者不在同一個交易裡（見已知限制） |
| 格式看檔案開頭的簽章（PNG、JPEG），不看檔名與 Content-Type；長寬從檔頭（PNG 的 IHDR、JPEG 的 SOF）讀，上限單邊 10,000、總像素 5,000 萬；檔名由系統產生（年/月/GUID） | 檔名與 Content-Type 都可以亂填；5 MB 的 PNG 解壓後可以是幾億像素，不擋的話瀏覽器解碼就吃掉幾 GB；不用使用者給的檔名就不會有路徑穿越，存檔時再確認路徑在根目錄底下 | 不解碼整張影像，檔頭正確、內容壞掉的檔案進得來（模型會回失敗） |
| 影像回應帶 `nosniff` 與 `Content-Security-Policy: sandbox`，要登入才能看 | 就算有偽裝成圖片的網頁，瀏覽器也不會把它當網頁執行 | `<img src>` 帶不了 token，前端要用 fetch 取回再轉成 blob URL |
| 同一片面板以 SHA-256 擋重複上傳 | 同一張圖傳兩次沒有意義，也會讓一致率重複計算 | 內容差一個位元組就算不同的圖 |
| 直接用 HTTP 呼叫 Gemini REST API，不裝 SDK；回應指定 JSON schema | 只用到一個端點，請求格式自己掌握；測試換掉 `HttpMessageHandler` 就好 | API 改版要自己跟 |
| AI 初判在背景佇列做：上傳存好就回應（狀態「排隊中」），背景 worker 一次取一張呼叫模型（`gemini-3.5-flash-lite`，實測約 2～3 秒，逾時 30 秒），前端有排隊中或處理中的影像時每 3 秒重抓 | 請求不受模型速度影響：模型慢、503、逾時都不會拖住上傳，也碰不到 Nginx 的 60 秒逾時；機台自動匯入的影像也走同一條路。一次只送一張，不會一口氣把模型的每分鐘額度打爆 | 上傳完要等幾秒才看得到建議，前端要輪詢。`gemini-3.5-flash` 實測一張要 50 秒以上，所以仍用 lite |
| 佇列存在資料庫（影像列的 `AiStatus`），不用記憶體佇列（`Channel`）或另外架訊息佇列 | 程序重啟後排隊中的照樣處理，不會掉工作；不必多一個 RabbitMQ 之類的元件要部署與監控；佇列狀態直接就是畫面要顯示的狀態 | worker 要輪詢資料庫（每 15 秒一次，加了 `(AiStatus, AiRequestedAtUtc)` 索引）；同一個程序裡的上傳另外用記憶體訊號叫醒 worker，不用等輪詢 |
| worker 取走時把狀態搶成「處理中」、時間改成取走的時間；寫回結果的條件是狀態與時間都沒變（`AiStatus`、`AiRequestedAtUtc` 是併發權杖） | 跟原本手動「重新初判」用同一套樂觀鎖：兩個 worker、或 worker 與按重試的人同時動手，只有一個寫得進去；卡太久被接手的那次，結果寫不回去，不會互蓋 | 搶輸的一方要重查；樂觀鎖在佇列很長、worker 很多時會有不少白做的查詢（見〈多個 API 實例〉） |
| 處理中超過 60 秒（模型逾時的兩倍）視為中斷：worker 自動接手，人也可以按「重新初判」（重新排隊）；排隊中的不能按重試 | 程序在等模型時重啟，那張不會永遠卡在處理中；排隊中的本來就會被處理，再按只是插隊 | 重啟後那張要等 60 秒才被接手。程序要結束時正在等的那張不記成失敗（留在處理中等接手），避免關機被誤記成「模型逾時」 |
| 失敗不自動重試，維持「人按重新初判」 | 失敗多半是 503、額度用完或格式不對，自動重試只會更快把額度打完；要不要重試留給人判斷 | 晚上沒人時失敗的影像會一直停在失敗 |
| 收件夾用輪詢（每 5 秒），不用 `FileSystemWatcher` | Docker Desktop 從 Windows 掛進容器的資料夾、網路磁碟都收不到檔案變更事件，輪詢在哪裡都可靠；「一批檢測完才吐一份檔」的情境，幾秒延遲無所謂 | 檔案多時每輪要列目錄；延遲最多一個輪詢間隔加 3 秒的穩定時間 |
| 檔案寫完才處理：暫存副檔名（`.tmp`、`.part`…）不處理；正式檔名要大小與修改時間連續 3 秒沒變，Windows 上還要能不共用地開啟 | 機台先寫暫存檔再改名是最可靠的約定（改名是原子的）；沒照約定的機台也不會被讀到寫一半的檔案 | 寫得很慢（超過 3 秒沒動又繼續寫）的檔案仍可能被讀到一半；Linux 沒有強制鎖，只能靠時間判斷 |
| 自動匯入的檔案存內容雜湊（`SourceFileSha256`，唯一）；處理前先查，匯入過的只搬檔、不再匯入 | 程序在「寫進資料庫」與「搬走檔案」之間中斷，重啟後同一個檔案還在收件夾，不能再多一筆匯入紀錄；資料列本來就有唯一鍵去重，這裡擋的是匯入紀錄 | 內容一模一樣的檔案只會匯入一次（本來也全部都是重複列） |
| 一次處理一個檔案，CSV 先、影像後；與網頁上傳撞在一起（409）就留著下一輪再試 | 同時丟進來的幾個檔案不會互相搶同一批資料；影像要先有面板才接得上 | 一個大檔會擋住後面的檔；沒有平行處理 |
| 一列都用不了（標題錯、每列都錯）才搬到 `failed`，部分錯誤照常匯入、搬到 `processed`，兩邊都寫報告 | 跟網頁上傳同一套「錯的列略過、其餘照常」；`failed` 裡的是要人處理的整份檔案 | 部分錯誤要看 `processed` 裡的報告才知道 |
| 影像以檔名（面板序號）接到最近一次判 NG 的檢測，上傳者記成 `auto-import`；找不到面板時等 10 分鐘（CSV 可能晚到），之後搬到 `failed` | 機台吐影像時只知道序號；重新檢測過的面板接到最新那次 | 序號對應錯（機台檔名寫錯）不會發現；`auto-import` 不是真的帳號，畫面上顯示「機台自動匯入」 |
| AI 只給建議，記在影像上，不動面板的複判狀態 | 判定責任在人；AI 判錯也不會悄悄改到良率 | 品保還是要每片自己按 |
| 模型的回應當外部輸入處理：Domain 驗證，不合格就記成失敗；呼叫失敗也記成失敗並可重試。畫面只顯示概括的原因（逾時、HTTP 狀態碼、格式不對），服務端的錯誤原文只寫 log | 模型服務常會 503（實測遇過），不該讓上傳失敗或變成 500；錯誤原文可能帶著雲端專案的資訊，檢視者不需要看到 | 不會自動重試，要人按「重新初判」；查細節要看 log |
| 已經有建議的影像不再重跑；重新初判只是把影像重新排進佇列，回 202 | 同一張圖的建議固定下來，一致率統計才有意義。worker 還在等模型時別人按重試、或兩人同時按，只有一個搶得到（其他回 409）。按鈕要不要顯示由後端用伺服器時間算好（`canReassess`），不受瀏覽器時鐘影響 | 換模型後舊圖不會自動重評 |
| 一致率以面板為單位，取最後上傳、且有建議的那張影像，對照面板目前的複判結果；複判畫面對照的也是同一張 | 一片面板最後只有一個人的判定；補拍的通常比較清楚。依上傳時間而不是初判時間：舊圖晚一點才重新初判成功，不代表它比較新 | 改判過的面板用改判後的結果比，看不出「AI 是否影響了第一次判斷」 |
| 初判評估依「AOI 判的缺陷類型」分組，混淆矩陣以「真不良」為陽性；缺陷類型只在 AI 與人都判真不良時，拿 AI 猜的類型跟機台的比 | 人複判只決定真不良或誤判、不改類型，能分組的只有機台的類型；人判誤判時機台的類型本身就不成立，AI 說誤判時沒有類型，這兩種比類型沒有意義 | 「人覺得是哪一種缺陷」沒有記錄，AI 的類型只能跟機台比，不能跟人比 |
| 信心門檻固定 0.5、0.7、0.9，各列「達到門檻的片數」與「其中一致的片數」；圖表畫片數不畫百分比 | 要回答的是「信心多高的建議可以參考」：門檻越高涵蓋越少、留下的越準，兩個數字要一起看；片數在樣本少時也不會誤導 | 門檻不能自己設；模型報的信心沒有校準，0.9 不代表九成會對 |
| 分母不到 30 片時，API 的 `rate` 回 null、畫面只寫「幾片裡幾片」；規則在 Domain（`SampleRate.Of`） | 3 片裡 2 片寫成 66.67% 看起來很精確，其實換一片就差 33 個百分點；擋在 Domain，MES 透過 API 拿也不會拿到誤導的比例 | 30 是經驗值，不是統計檢定；舊的一致率端點維持原樣，仍會對少量樣本給百分比 |
| 一致率與初判評估共用同一個取圖規則（`AiAgreement.LatestReviewedPerPanel`）與同一個查詢 | 兩張報表的「片數」才對得起來 | 改規則會同時影響兩邊（這正是要的） |
| 沒設定 `Gemini:ApiKey` 也能啟動；`Gemini:Endpoint` 設錯（不是 http／https 完整網址）則啟動失敗 | 金鑰是選用的，沒有金鑰時影像照樣能存、能看；網址設錯是部署錯誤，啟動時就擋下比每次上傳才失敗好查 | 狀態記成「沒設定」，之後補了金鑰要手動重新初判 |

## 多個 API 實例

目前假設只跑一個 API 容器。背景服務在多個實例同時跑時的行為：

| 部分 | 多實例時 | 要怎麼改 |
|---|---|---|
| AI 初判佇列 | 正確性沒問題：取走與寫回都有併發權杖，兩個 worker 搶同一張只有一個成功，搶輸的換下一張。效率差：大家都查「最早排隊的那一張」，同一時間多半撞在同一張，搶輸的白查一次；一個實例的上傳只叫得醒自己的 worker，其他實例要等 15 秒輪詢 | 改成 `SELECT ... FOR UPDATE SKIP LOCKED`（Oracle）／`WITH (UPDLOCK, READPAST)`（SQL Server）一次領一批，各領各的；量再大就換成真的訊息佇列（RabbitMQ、Azure Service Bus），資料庫只存結果 |
| 中斷的工作 | 一個實例在等模型時掛掉，其他實例 60 秒後自動接手（靠時間判斷，不需要知道對方死了沒） | 不用改；但 60 秒要大於任何一次模型呼叫可能花的時間，換成更慢的模型要一起調 |
| 收件夾 | 不會重複匯入：檔案雜湊與資料列都有唯一索引，後寫的那個被擋下、下一輪看到「匯入過」只搬檔。但大家都在掃同一個資料夾、同一個檔案會被好幾個實例讀，搬檔時晚一步的會遇到「檔案不見了」，記一筆警告、下一輪就沒了 | 只讓一個實例開自動匯入（其他實例不設 `Inbox:Path`），或先用原子的改名把檔案「認領」到自己的處理中資料夾再處理 |
| 檔案穩定判斷 | 每個實例自己記「上一輪看到的大小」，互不影響 | 不用改 |

## 驗證方式

- `dotnet test`：Domain 84 個單元測試；API 專案 98 個（71 個整合測試＋8 個影像儲存的路徑檢查＋19 個收件夾檔名與穩定判斷），共 182 個。AI 初判與自動匯入的整合測試跑真的背景服務：上傳後輪詢到結果出來、在資料庫直接留一張「排隊中」或「處理中 61 秒」的影像模擬重啟、收件夾用暫存資料夾實際丟檔。Gemini 在整合測試裡換成假的 HTTP handler，不打真的 API。整合測試預設起 SQL Server，`AOI_TEST_DATABASE=Oracle` 改起 Oracle；同一套測試兩邊都要過，才敢說「兩種資料庫都支援」。
- 效能：Oracle 與 SQL Server 各灌 100 萬筆，量常用查詢在調整索引前後的時間與讀取量，見〈資料庫效能〉。
- CI：build＋全部測試（兩種資料庫各一次）；另一個 job 用 SQL Server 服務容器套 migration，登入後匯入範例 CSV 並檢查報表內容。兩個都過才建置映像。
- 自動匯入與背景初判（Oracle 的 compose，模型 `gemini-3.1-flash-lite`）：把 `samples/aoi-20261213.csv`（已匯入過）、`samples/aoi-with-errors.csv` 與一份新檔、一張以面板序號命名的影像用 `docker compose cp` 丟進收件夾，5 秒內全部搬進 `processed`：舊檔報告「重複略過 1500」、有錯的檔案列出 4 行原因、新檔匯入 4 列並列出 1 行錯誤，影像接到那片 NG 面板、由 worker 初判成刮傷（約 2 秒）。網頁上傳一張影像 72 ms 回 201，1 秒後是處理中、2 秒後拿到建議。
- AI 初判評估（Oracle 的 compose）：示範資料庫只有 1 片已複判且有建議的面板，API 回 `rate: null`、`isSmallSample: true`，報表顯示「1 / 1 片」而不是 100%。
- 模型對範例影像的判斷：在 Oracle 的 compose 上傳 `samples/images/` 的刮痕、異物、亮點與無缺陷四張圖，Gemini 分別回真不良（刮傷 0.99、異物 0.99、壞點 0.98）與疑似誤判（0.95），每張約 2 秒；其中一次 Gemini 回 503，畫面顯示失敗原因，按「重新初判」後成功。Mura 那張（亮度只高 14 灰階、邊界模糊）模型判成疑似誤判（0.95）：低對比的色不均是它看不出來的例子，也是一致率要統計的原因。
- 手動實跑：Oracle 與 SQL Server 兩組 compose 各自匯入 7 天範例 CSV。兩邊每台機台的總片數與良率數字相同；重複匯入同一份檔案回報 1500 筆重複、0 筆新增；`samples/aoi-with-errors.csv` 回報正確的行號與原因。

## 資料庫效能

最常用的查詢是良率報表（報表頁每次載入會打三次同一個彙總查詢）與檢測結果清單（預設畫面是「近 7 天、NG、待複判」，品保人員整天開著）。用 100 萬筆檢測結果量了調整前後，依結果換掉兩個索引、改了一個排序寫法。

### 量測環境與方法

| 項目 | 內容 |
|---|---|
| 資料量 | 100 萬筆檢測結果，60 天（每天約 16,667 片）、3 台機台；NG 53,296 片（5.3%），其中待複判 6,215 片（最後 7 天）。資料由列號算出來、不用亂數，Oracle 與 SQL Server 兩邊內容相同 |
| 灌資料耗時 | Oracle 3 分 35 秒～5 分 40 秒（量了兩次）、SQL Server 43.5 秒（`INSERT ... SELECT`，資料表上已有索引） |
| 主機 | Intel Core i7-12700K（12 核 20 執行緒）、64 GB RAM、NVMe SSD，Windows 11 + Docker Desktop（WSL2，VM 分到 20 CPU、31 GB） |
| 資料庫 | Oracle Database 23ai Free（`gvenzl/oracle-free:23-slim-faststart`，Free 版最多用 2 個 CPU 執行緒、2 GB 記憶體）；SQL Server 2022（`mssql/server:2022-latest`） |
| 時間 | 從主機打真的 API（`scripts/perf/MeasureApi.cs`），每個情境暖機 2 次後量 21 次取中位數，單位毫秒。含 HTTP 與 JSON，是使用者感受到的時間。Oracle 計時時 `statistics_level` 是預設的 `TYPICAL` |
| 讀取量 | Oracle 另外量一輪：`statistics_level = ALL` 之後用 `DBMS_XPLAN.DISPLAY_CURSOR(..., 'ALLSTATS LAST')` 取最後一次執行的實際計畫與 buffers，這一輪的時間不採用（逐列統計有額外開銷，全表掃描被拖慢得最多）。SQL Server 用 `sys.dm_exec_query_stats` 的每次平均邏輯讀取。量的是 API 實際送出的 SQL，不是手寫的近似版本 |

這台機器同時跑著別的容器，時間會飄，所以索引「調整前→調整後→調整前→調整後」來回各量兩輪，表格裡兩個數字就是兩輪的中位數；讀取量不受機器忙不忙影響，是主要依據。Docker Desktop 的 VM 時鐘實測會前後跳好幾秒（Oracle alert log 有記錄），所以資料庫自己算的經過時間不採用，時間一律在主機上量。

### 結果

調整前是原本的索引與查詢；調整後是 `QueryIndexes` migration 加上排序改寫。

**Oracle**

| 情境 | 調整前 (ms) | 調整後 (ms) | 讀取量（buffers） | 計畫的變化 |
|---|---:|---:|---|---|
| 良率報表 7 天（依日） | 52 / 55 | 37 / 37 | 30 天那次：10,888 → 3,980 | 全表掃描 → 只掃 `TimeRange` 索引，不回表 |
| 良率報表 30 天（依日） | 137 / 143 | 148 / 145 | （同上） | 同上 |
| 良率報表 7 天、單一機台 | 36 / 50 | 14 / 14 | 10,884 → 923 | 全表掃描 → 索引範圍掃描 |
| 清單預設畫面（7 天 NG 待複判） | 11 / 12 | 3.2 / 3.0 | 筆數 1,981 → 41；分頁 1,987 → 59 | 索引＋回表＋整段排序 → 索引倒著讀，讀到 50 筆就停（`WINDOW NOSORT STOPKEY`） |
| 清單：30 天 NG 色不均 | 65 / 65 | 66 / 63 | 筆數 10,882 → 7,987；分頁 10,888 → 10,888 | 筆數改掃索引；分頁仍是全表掃描 |
| 清單：單日全部，第 1 頁 | 33 / 33 | 34 / 34 | 分頁 10,888 → 10,888 | 沒變，仍是全表掃描 |
| 清單：單日全部，第 200 頁 | 39 / 47 | 40 / 44 | （同上） | 沒變 |

**SQL Server**

| 情境 | 調整前 (ms) | 調整後 (ms) | 邏輯讀取（每次平均） | 計畫的變化 |
|---|---:|---:|---|---|
| 良率報表 7 天（依日） | 59 / 64 | 74 / 68 | 7 天與 30 天平均：12,791 → 2,485 | 叢集索引掃描 → `TimeRange` 索引 seek |
| 良率報表 30 天（依日） | 351 / 320 | 424 / 406 | （同上） | 同上 |
| 良率報表 7 天、單一機台 | 48 / 55 | 39 / 36 | 12,791 → 888 | 同上 |
| 清單預設畫面（7 天 NG 待複判） | 53 / 73 | 16 / 3.5 | 筆數 20,190 → 40；分頁 20,290 → 264 | 兩個單欄索引交集＋回表 → `ReviewQueue` 索引 seek |
| 清單：30 天 NG 色不均 | 36 / 35 | 48 / 39 | 筆數 12,789 → 3,816；分頁 12,889 → 352 | 叢集索引掃描 → 索引 seek |
| 清單：單日全部，第 1 頁 | 27 / 25 | 9.8 / 4.0 | 分頁（第 1、200 頁平均）12,889 → 16,159 | 掃描＋排序 → 索引倒著讀＋回表（跳過的列也要回表，所以讀取量反而多，但不用排序） |
| 清單：單日全部，第 200 頁 | 27 / 28 | 14 / 11 | （同上） | 同上 |

**只改排序、或只換索引**（同樣兩輪，用來看兩個改動各自的效果）

| 情境 | 資料庫 | 調整前 | 只改排序（舊索引） | 只換索引（舊排序） | 兩個都改 |
|---|---|---:|---:|---:|---:|
| 清單預設畫面 | Oracle | 11 / 12 | 10 / 12 | 12 / 11 | 3.2 / 3.0 |
| 清單：單日全部，第 1 頁 | SQL Server | 27 / 25 | 7.8 / 7.2 | 24 / 19 | 9.8 / 4.0 |

Oracle 的預設畫面要兩個一起改才有效：只換索引，排序的第二個鍵方向不一致，還是要整段排序；只改排序，舊索引裡沒有時間，也排不了。SQL Server 的非叢集索引本來就帶著叢集鍵（Id），所以單日清單光改排序就快了約 3 倍。

**寫入成本**（`scripts/perf/WriteCost.cs`：在同結構的暫存表套兩種索引組合，各寫入 10 萬列，交替 5 輪取中位數；不動正式資料表）

| 資料庫 | 調整前 (ms) | 調整後 (ms) | 被換掉的兩個索引合計大小（每 10 萬列） |
|---|---:|---:|---:|
| Oracle | 9,973 | 18,354 | 9.0 MB → 17.0 MB |
| SQL Server | 1,567 | 1,413 | 8.9 MB → 14.1 MB |

這是一次 `INSERT ... SELECT` 寫 10 萬列量的，只拿來比較兩種索引組合；API 匯入是 EF Core 分批送 INSERT，每批的往返與 EF 本身的開銷不在裡面，套到匯入時間上只是近似。

### 決定

| 改了什麼 | 為什麼 |
|---|---|
| `IX_INSPECTION_RESULTS_TimeRange`（`InspectedAtUtc, Id, MachineId, AoiVerdict, DefectType, ReviewStatus`）取代只有 `InspectedAtUtc` 的索引 | 報表要的欄位都在索引裡，Oracle 從全表掃描變成只讀索引，讀取量少六到九成，7 天報表快約 30%、單一機台快約 60%～70%；開頭是時間，原本時間索引能做的它都能做 |
| `IX_INSPECTION_RESULTS_ReviewQueue`（`ReviewStatus, AoiVerdict, InspectedAtUtc, Id`）取代只有 `ReviewStatus` 的索引 | 預設畫面的篩選與排序都在索引裡：筆數只數索引，分頁讀 50 筆就停。讀取量少了 97% 以上，時間 Oracle 快約 3.5～4 倍、SQL Server 快約 3～20 倍 |
| 清單排序從「時間新到舊、Id 小到大」改成「時間新到舊、Id 大到小」 | 同一秒的兩片誰先誰後對使用者沒有差別，但方向一致時，索引整個倒著讀就是這個順序，不必先排序（兩個改動各自的效果見上表） |

第一版只換成（`InspectedAtUtc, MachineId, AoiVerdict, DefectType, ReviewStatus`）與（`ReviewStatus, InspectedAtUtc`），沒有改查詢（`scripts/perf/experiment-v1-*.sql`）。報表的讀取量一樣降了，但預設畫面在 Oracle 反而變差：buffers 從 2,590 變成 6,253（這組數字是在另一份資料上量的，順序與上表無關），因為 `AoiVerdict` 不在索引裡還是要回表，排序的第二個鍵 `Id` 也不在，整段 6,215 筆仍要排序。補上這兩欄、把排序方向改成一致後，才變成讀 59 個 buffers 就結束。

### 取捨與還沒解決的

- **寫入變慢**：Oracle 每寫一列多花約 0.08 ms（10 萬列從 10 秒變 18 秒），SQL Server 量不出差別；兩個索引的空間約多 1.6～1.9 倍。照這個比例，一份一天的 CSV（三台機台約 1,500 列）在 Oracle 多約 0.1 秒（近似，見上面寫入成本的說明）。這個系統讀遠多於寫（匯入一天幾次，報表與清單整天在查），所以接受。若改成即時逐片寫入、每秒幾百片，要重新評估。
- **SQL Server 有三個情境變慢**（兩輪各自比較）：報表 7 天慢 27%／8%、30 天慢 21%／27%，「30 天 NG 色不均」清單慢 32%／12%；雖然這三個的邏輯讀取都降到三分之一以下。這個環境資料全部在記憶體裡、計畫是 20 條執行緒平行，時間主要花在每列算台灣日期與 hash 彙總，少讀的頁數省不到時間；原因沒有再往下追。Oracle 的 30 天報表也沒有變快（慢 8%／2%）。索引定義放在 Infrastructure、兩種資料庫共用，所以以預設的 Oracle 為準，SQL Server 這部分接受。
- **報表 30 天仍要 140～420 ms**：讀取量已經降了，剩下的是 50 萬列逐列算 `TRUNC(... + 8 小時)` 再彙總。再快要改資料模型，例如存一欄台灣日期、或每天預先彙總一張日報表；目前沒做。
- **Oracle 的單日清單（沒有其他篩選）仍是全表掃描**：一天約 1.7% 的資料，最佳化器估計「讀索引再逐列回表」比整表多區塊讀取貴，就算現在可以讀到第 50 筆就停也沒選。實測約 33～47 ms，沒有再用 hint 或改寫去逼它。
- **`ReviewQueue` 只照顧預設畫面**：預設畫面再加機台篩選時，機台是透過代碼 join 機台表比對，不在索引裡，要讀完範圍內的索引項目、回表後才篩；只篩複判狀態、不篩 NG 時，第二欄 `AoiVerdict` 沒有條件，時間順序不連續，還是要排序。這兩種用法沒有量，也沒有為它們加索引。
- 只量了查詢本身，沒有量多人同時使用時的併發與鎖。

### 重現方式

以下用 Git Bash；`PERF_DB_PASSWORD` 只給這個暫時環境用，要符合 SQL Server 的複雜度規則（大小寫、數字），而且**不要含 `@` 或 `/`**（會弄壞 sqlplus 的連線字串）。

```bash
export PERF_DB_PASSWORD='PerfOnly2026x'
export MSYS_NO_PATHCONV=1   # Git Bash 才需要：不要把 /tmp/... 轉成 Windows 路徑
dotnet tool restore         # dotnet-ef
docker compose -f scripts/perf/compose.perf.yaml --profile sqlserver up -d --build  # 埠號 1522／1434／5081／5082，跟正式那組錯開

ORA="aoi/$PERF_DB_PASSWORD@//localhost:1521/FREEPDB1"; SYS="system/$PERF_DB_PASSWORD@//localhost:1521/FREEPDB1"
SQLCMD="docker exec aoi-perf-mssql-1 /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P $PERF_DB_PASSWORD -d aoi"
for f in seed-oracle.sql reset-oracle.sql reset-oracle-allstats.sql plans-oracle.sql; do docker cp scripts/perf/$f aoi-perf-oracle-1:/tmp/; done
for f in seed-sqlserver.sql reset-sqlserver.sql plans-sqlserver.sql; do docker cp scripts/perf/$f aoi-perf-mssql-1:/tmp/; done

# 1. 建 schema 到「調整前」（QueryIndexes 的前一個 migration）
export Auth__SigningKey=design-time-only-key-0123456789abcdefghij
Database__Provider=Oracle ConnectionStrings__Aoi="User Id=aoi;Password=$PERF_DB_PASSWORD;Data Source=localhost:1522/FREEPDB1" \
  dotnet ef database update DefectImages --project src/AoiTracker.Migrations.Oracle --startup-project src/AoiTracker.Api
Database__Provider=SqlServer ConnectionStrings__Aoi="Server=localhost,1434;Database=aoi;User Id=sa;Password=$PERF_DB_PASSWORD;TrustServerCertificate=True" \
  dotnet ef database update DefectImages --project src/AoiTracker.Migrations.SqlServer --startup-project src/AoiTracker.Api

# 2. 灌 100 萬筆（60 天）；腳本最後會收集統計
docker exec aoi-perf-oracle-1 sqlplus -s "$ORA" @/tmp/seed-oracle.sql 1000000 60
$SQLCMD -v RowCount=1000000 DayCount=60 -i /tmp/seed-sqlserver.sql

# 3. 每一輪計時：重新收集統計、清快取 → 打 API
echo "EXEC DBMS_STATS.GATHER_SCHEMA_STATS(ownname => USER, cascade => TRUE);" | docker exec -i aoi-perf-oracle-1 sqlplus -s "$ORA"
docker exec aoi-perf-oracle-1 sqlplus -s "$SYS" @/tmp/reset-oracle.sql          # statistics_level=TYPICAL＋清 cursor
$SQLCMD -Q "UPDATE STATISTICS INSPECTION_RESULTS WITH FULLSCAN" && $SQLCMD -i /tmp/reset-sqlserver.sql
dotnet run scripts/perf/MeasureApi.cs -- http://localhost:5081 21   # Oracle
dotnet run scripts/perf/MeasureApi.cs -- http://localhost:5082 21   # SQL Server
$SQLCMD -W -s "|" -i /tmp/plans-sqlserver.sql                               # SQL Server 的讀取量與運算子

# 4. Oracle 的計畫另外一輪抓（這一輪的時間不採用），抓完改回 TYPICAL
docker exec aoi-perf-oracle-1 sqlplus -s "$SYS" @/tmp/reset-oracle-allstats.sql
dotnet run scripts/perf/MeasureApi.cs -- http://localhost:5081 21
docker exec aoi-perf-oracle-1 sqlplus -s "$SYS" @/tmp/plans-oracle.sql
docker exec aoi-perf-oracle-1 sqlplus -s "$SYS" @/tmp/reset-oracle.sql

# 5.「調整後」：兩邊都 dotnet ef database update QueryIndexes，再做一次第 3、4 步；要量來回就再 update DefectImages
# 6. 寫入成本（不動正式資料表）
dotnet run scripts/perf/WriteCost.cs -- oracle "User Id=aoi;Password=$PERF_DB_PASSWORD;Data Source=localhost:1522/FREEPDB1"
dotnet run scripts/perf/WriteCost.cs -- sqlserver "Server=localhost,1434;Database=aoi;User Id=sa;Password=$PERF_DB_PASSWORD;TrustServerCertificate=True"

docker compose -f scripts/perf/compose.perf.yaml --profile sqlserver down -v   # 整組清掉
```

排序改寫屬於 API 程式：量「調整前」時要用改寫前的版本建 API 映像（例如 `git worktree add` 到這個 commit 的前一個，另外起一個 API 容器），新舊兩個 API 可以同時連著同一個資料庫輪流量。Oracle Free 在這台機器偶爾會斷線（`ORA-03135`），`dotnet ef database update` 失敗時用 `dotnet ef migrations list` 確認實際套到哪裡再重跑。

## 已知限制

這些是目前刻意沒做、或實測時發現的行為，不是未發現的 bug：

**匯入**
- CSV 用逗號直接切欄位，**不支援引號包起來的欄位**（欄位內含逗號會被當成欄位數錯誤）。
- 只讀 UTF-8（含 BOM）。若機台輸出 Big5，中文欄位會變亂碼；目前的欄位都是英數，不受影響。
- 整份檔案讀進記憶體，上限 5 MB。更大的檔案要改成串流處理。
- 重複匯入或全部被略過的檔案，仍會留下一筆匯入紀錄（`AcceptedRows = 0`），匯入記錄會被這類紀錄塞滿。
- 面板序號匯入時一律轉成大寫。SQL Server 預設不分大小寫、Oracle 分，不統一的話同一份檔案在兩邊的去重結果會不同。
- 檢測時間與查詢日期只接受 2000-01-01 到 2100-12-31；超出的檢測時間算那一列錯，超出或沒帶的查詢日期回 400。
- 去重的鍵是（機台、面板序號、檢測時間）。同一片面板在不同時間重新檢測，算兩筆檢測，良率以「檢測次數」計，不是以「面板片數」計。
- 兩個人同時匯入內容重疊的檔案時，兩邊都先查到「資料庫還沒有」，後寫入的那份被唯一索引擋下、整個交易回滾，API 回 409 請對方重新上傳（重傳時已存在的列會被略過）。沒有自動重試，也沒有用鎖讓匯入排隊：這種情況少見，資料靠唯一索引保證不會重複。寫入前會依唯一鍵排序，讓同時匯入的請求用相同順序取鎖以避免死結；但「順序不同的重疊檔案同時匯入」沒有實際測過，萬一還是死結，被選為犧牲者的那個請求會回 500。整合測試同時送 6 份相同的 400 列檔案，檢查每一份不是 200 就是 409、最後資料庫剛好 400 筆。

**登入與權限**
- 示範帳號與密碼寫在 migration 的種子資料裡，是公開的。沒有帳號管理畫面、改密碼、登入失敗次數限制。
- token 8 小時有效，期間無法撤銷；帳號被刪除後，`/api/auth/me` 會回 401，但其他端點在 token 過期前仍然可用，因為角色是從 token 讀的，不是每次查資料庫。
- token 存在瀏覽器的 sessionStorage，頁面若有 XSS 漏洞就拿得走（目前沒有 `v-html`，也沒有把使用者輸入當 HTML 顯示）。
- Swagger 在正式環境也開著，而且沒有接上 token 輸入，要自己加 header 才能試。
- MES／ERP 要呼叫 API 也得先用一個帳號登入拿 token，沒有另外做給系統用的 API key。

**複判**
- 歷史表只增不改是靠程式沒有提供修改與刪除的路徑，資料庫層沒有用權限或觸發器擋。
- migration 會替升級前就複判過的面板補一筆歷史（待複判 → 當時的結果），但更早之前有沒有被改過查不到；補資料的 SQL 只在空資料表上跑過（測試啟動時），沒有拿真的舊資料驗證。
- 複判歷史沒有分頁，也沒有「依人員查詢所有複判」的畫面。
- 兩人先後複判同一片：後送出的人帶的 `seenStatus` 已經過期，回 409，有端到端的 HTTP 測試。兩人幾乎同時（都讀到舊狀態才寫入）由併發權杖擋下，這條路只有 EF Core 層級的測試。

**自動匯入**
- 收件夾只掃第一層，不看子資料夾；`processed`／`failed` 不會自動清，檔案會一直累積。
- 寫得很慢（中間停超過 3 秒）又沒有用暫存檔改名的機台，檔案可能被讀到一半；讀到一半的檔案多半是最後一列欄位數不對，會被當成錯誤列。
- 收件夾檔案的報告只寫在檔案旁邊，網頁上看得到匯入紀錄（來源「自動匯入」），看不到 `failed` 裡的檔案；整份失敗的檔案仍會留下一筆 0 列的匯入紀錄。
- 影像只靠檔名的序號對應面板，同一序號重新檢測過時接到最近一次判 NG 的那筆；比 CSV 早到超過 10 分鐘的影像會搬到 `failed`，要人重新丟一次。
- 檔案被別的程式鎖住、沒有讀取權限時，每一輪記一筆警告、留在收件夾，不會自己搬到 `failed`。
- 只有一個實例時才保證「同一個檔案只被一個程序處理」，多實例見〈多個 API 實例〉。

**瑕疵影像**
- 寫檔與寫資料庫不在同一個交易：資料庫寫入失敗會刪掉剛寫的檔案，但程序剛好在兩步之間中斷時，會留下沒有紀錄的檔案（不影響功能，只佔空間）；沒有定期清理。
- 影像不能刪除，也沒有數量上限；不解碼、不去除 EXIF 等中繼資料。
- 只收 PNG、JPEG；機台若輸出 BMP、TIFF 要先轉檔。
- AI 初判一次只處理一張；一次丟進幾百張影像要排好幾分鐘（每張 2～3 秒）。
- worker 寫回結果時資料庫剛好出錯，那張停在「處理中」，60 秒後 worker 自動接手、再問一次模型（多花一次額度）。
- 同一個程序的上傳會立刻叫醒 worker；別的程序（或重啟前）排進來的要等下一輪輪詢，最多 15 秒。
- 模型自己報的信心沒有校準過，只能參考；範例影像是程式畫的，不代表真實產線影像的準確度。
- 一致率只比「真不良／誤判」；AI 猜的缺陷類型只在初判評估裡跟機台的類型比（人不記類型）。兩者都是跟面板目前的結果比，改判前的判斷不算。
- 初判評估的信心門檻固定 0.5、0.7、0.9；只有表格與一張片數圖，沒有依機台或日期拆開，也沒有匯出 Excel。

**報表**
- 未複判的 NG 片暫時算不良，所以「實際良率」在複判完成前偏保守。
- Excel 匯出沒有機台篩選。
- 機台清單寫在 migration 的種子資料裡，新增機台要新增 migration。
- 範例資料沒有複判時，圖表上「AOI 良率」與「實際良率」兩條線會完全重疊，只看得到一條。

**未來方向**：接公司的單一登入、帳號管理、CSV 串流匯入、多個 API 實例（佇列改用 `SKIP LOCKED` 或訊息佇列）、部署到雲端。
