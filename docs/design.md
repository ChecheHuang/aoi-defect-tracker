# 設計說明

這份文件說明系統怎麼運作、每個主要決定的理由與代價，以及目前已知的限制。規格見 [`spec.md`](spec.md)，使用方式見 [README](../README.md)。

## 要解決的問題

AOI 機台每檢測完一批面板輸出一份 CSV。品保人員要把它匯入、複判機台判成 NG 的面板（真不良或誤判）、看每天每台機台的良率，並把報表交給主管；MES／ERP 也要能用 API 拿同一份資料。

## 整體流程

```
匯入：CSV（網頁上傳，或收件夾背景服務讀到寫完的檔案）→ 逐列驗證（Domain）→ 去重 → 寫入（一個交易）→ 收件夾的檔案搬到 processed／failed、旁邊寫報告
複判：NG 片 → 檢查看到的狀態是否過期 → 驗證複判內容 → 狀態轉換＋新增一筆歷史 → 同一個交易寫入（UPDATE 帶併發條件）
報表：資料庫 GROUP BY → 幾十列 bucket → 良率公式（Domain）→ JSON／Excel
告警：匯入或複判寫入之後 → 撈有變動的機台日與前 7 天的 bucket → 規則判斷（Domain）→ 沒通知過的事件寫進 YIELD_ALERTS → 告警 worker 送 webhook、失敗排重試
影像：上傳（或收件夾裡以面板序號命名的影像）→ 依檔案簽章驗證格式與大小（Domain）→ 寫檔（volume）→ 寫中繼資料、狀態「排隊中」→ 回應
Microsoft 登入（選用）：後端發一次性 nonce → MSAL 彈出視窗帶著 nonce 拿 ID token → POST /api/auth/entra → 驗簽章（JWKS）、iss、aud、效期、token 類型、nonce（比對後作廢）→ 以 oid＋tid 找或建帳號、依 App Roles（或 oid 對照表）決定角色（Domain）→ 發本系統的 token
AI 初判 worker：取最早排隊的一張、搶成「處理中」（併發權杖）→ 呼叫 Gemini → 解析建議（Domain）→ 記在影像上（成功、失敗或沒設定金鑰）
```

程式分層依「有沒有 I/O」切開：

| 專案 | 內容 | I/O |
|---|---|---|
| `AoiTracker.Domain` | CSV 列驗證、良率計算、複判規則、外部登入的帳號與角色對應、台灣時間換算、影像格式驗證、AI 回應解析、AI 一致率與初判評估、良率告警規則與送出重試排程 | 無，全部是純函式 |
| `AoiTracker.Infrastructure` | DbContext、模型設定、影像檔儲存（`IImageStore`＋檔案系統實作） | 資料庫、檔案 |
| `AoiTracker.Migrations.*` | 各 provider 的 migration | — |
| `AoiTracker.Api` | Controller、匯入與影像上傳編排、報表查詢、Excel；背景服務：收件夾自動匯入（檔名規則與「寫完了沒」的判斷是純函式）、AI 初判 worker（呼叫 Gemini）、告警送出 worker（webhook） | HTTP＋資料庫＋檔案＋外部 API |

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
| Microsoft Entra ID 登入：前端用 MSAL 拿 ID token，後端驗證後換發本系統自己的 JWT，之後的請求只認本系統的 token | 授權規則、複判人員取登入身分、8 小時效期、`/api/auth/me` 全部只有一套，帳號密碼與 Microsoft 登入走同一條路；角色（品管／檢視者）是本系統的概念，存在本系統的帳號上，報表的複判人員也要對得到 `APP_USERS` 的一列 | 多一個換 token 的往返；Entra 那邊停用帳號或拿掉角色，要等本系統的 token 過期（最多 8 小時）才生效 |
| 不直接拿 Entra 的 access token 打 API | access token 的對象（`aud`）是「要呼叫的 API」，要另外在 Entra 開一個 API 範圍（scope）並讓 API 接受第二種 token；兩種 token 並存時，每個端點都要考慮「這是哪一種、角色從哪來」。access token 預設一小時就過期，前端還要處理靜默續期 | 將來別的系統（MES）要用 Entra 的應用程式身分打 API 時，還是得加 access token 的驗證 |
| 簽章金鑰也要屬於 token 的 issuer（`Microsoft.IdentityModel.Validators` 的 `EnableAadSigningKeyIssuerValidation`）：Entra 的 JWKS 每把金鑰都帶 `issuer`，跟 token 的 `iss`（代入 `tid` 後）對不上就不收 | 2023 年的 Storm-0558 事件，攻擊者拿到一把不該能簽公司帳號 token 的金鑰，簽出來的 token 被只檢查「簽章對、iss 對」的應用程式接受；Microsoft 之後建議驗證端加上這道檢查。整合測試讓 JWKS 裡的金鑰標成別的租用戶，簽章正確也被擋下 | 金鑰沒有 `issuer` 欄位時這道檢查不生效（Entra 的金鑰都有） |
| 後端自己驗 ID token：`ConfigurationManager` 抓 OIDC metadata 與 JWKS，`JsonWebTokenHandler` 驗簽章、`aud`、效期、只收 RS256、`typ` 必須是 JWT；沒有用 Microsoft.Identity.Web，也沒有加第二個 JwtBearer scheme | 只有一個端點要驗 Entra 的 token，用 JwtBearer 已經帶進來的 IdentityModel 套件就夠；第二個 scheme 會讓所有端點都能直接收 Entra 的 token，等於變成上一列刻意不做的事。metadata 快取 12 小時，遇到不認得的 `kid` 會要求重抓，但兩次至少隔 `RefreshInterval`（5 分鐘）：整合測試用真的 `ConfigurationManager` 接假的 HTTP 端點，送 20 個亂填 `kid` 的 token，JWKS 最多只被抓 2 次。只收 RS256 擋掉 `alg: none` 與 alg confusion（拿公開的 RSA 公鑰當 HS256 密鑰自己簽），兩種都有測試 | Entra 協定的細節（issuer 規則、哪些 claim 代表 access token）要自己寫、自己跟 |
| Microsoft 連不上時，同一時間只有一個請求去抓 metadata，失敗後冷卻 30 秒，期間直接 401（`EntraMetadata`）；抓到過一次之後就沿用快取 | 實測 `ConfigurationManager` 在「還沒成功抓過」時不節流：每次呼叫都重抓（測試裡連續 3 次就打了 3 次），每次等到 10 秒逾時，登入請求會排隊拖住 API。冷卻期間連 Microsoft 都不碰，整合測試確認 10 個請求只抓 1 次、冷卻過後恢復 | 冷卻期間就算 Microsoft 已經恢復，也要等滿 30 秒才登得進來 |
| `iss` 用 metadata 的 issuer 比對；多租用戶只開 `organizations`（不支援會收個人帳號的 `common`），此時 metadata 給的是 `https://login.microsoftonline.com/{tenantid}/v2.0` 範本，把 token 自己的 `tid` 代進去後必須完全相同，而且 `tid` 要在 `Entra:AllowedTenantIds` 裡；Microsoft 個人帳號的租用戶（`9188040d-…`）一律不收 | 只比範本的話任何組織簽的 token 都會過；只看 `tid` 的話 `tid` 與 `iss` 不一致的 token 也會過，兩個條件缺一不可。允許清單是必填：任何人都能免費自建租用戶，`organizations` 不加限制等於誰都能登入，對方的管理員還能替自己指派 `AOI.QA`。個人帳號誰都能申請，設定檢查不讓它進清單，驗證時再擋一次 | 新的子公司租用戶要加進設定才登得進來 |
| ID token 要有正面訊號：必須帶著後端發的 nonce；有 `scp`、`idtyp`、`azp`、`appid` 任何一個就不收；簽發（`iat`）超過 10 分鐘的不能換；時鐘偏差容忍 2 分鐘 | 同一個應用程式註冊拿到、打給自己的 access token，`aud` 也可能是 client id，只看 `aud` 擋不住；那四個 claim 只出現在 access token（或應用程式自己拿的 token），ID token 一個都沒有。只靠「沒有某個 claim」是負面判斷，加上「一定有我們發的 nonce」才是正面確認這是為這次登入簽的 ID token | — |
| 不用登入的登入端點（帳號密碼、Microsoft 登入與 nonce）用 ASP.NET Core 內建的 `AddRateLimiter` 依來源 IP 限流：三個合計每分鐘 30 次（固定視窗），超過回 429、帶 `Retry-After` | 擋暴力猜密碼，也擋拿大量假 token 來灌換 token 端點（每次都要驗簽章）。來源 IP 在 Nginx 後面要從 `X-Forwarded-For` 取（`UseForwardedHeaders`），但只相信 `ReverseProxy:KnownNetworks` 列的網段（compose 預設 Docker 的私有網段）送來的標頭，且只取最後一個（Nginx 用 `$proxy_add_x_forwarded_for` 附加的那個），使用者自己帶的假位址不會被採用；不在信任網段的請求帶 `X-Forwarded-For` 直接忽略。整合測試涵蓋同一 IP 超量、不同使用者分開算、偽造標頭 | 公司對外只有一個 NAT IP 時大家共用一桶，30 次是取捨；限流狀態在記憶體，多實例各算各的。信任的是整個私有網段：能直接連到 API 埠號、又在這些網段裡的人可以偽造來源 IP，所以 API 的埠號不能對外開放 |
| 反向代理的層數可設定（`ReverseProxy:ForwardLimit`，預設 1、1～5 以外啟動失敗），直接交給 `ForwardedHeadersOptions.ForwardLimit`；正式環境 Caddy → Nginx 設 2 | Caddy 預設把使用者帶的 `X-Forwarded-For` 整個換成真正的來源（原始碼 `addForwardedHeaders`：不在 `trusted_proxies` 就直接覆寫），Nginx 再附加 Caddy 的位址；只取最後一個會讓全站算成 Caddy 一個 IP，任何人連打 30 次錯密碼就讓所有人登不進來。查證過內建中介軟體的行為（`ForwardedHeadersTests` 直接跑它）：從右往左、最多 `ForwardLimit` 個，每一步「目前的來源」都要在 KnownProxies／KnownNetworks 裡才繼續，遇到不信任或不是 IP 的值就停並保留已處理的部分；`null` 是不設上限。這正好是需要的語意，不用自己寫取 IP 的函式。不能改成「跳過所有信任位址、取第一個不信任的」：本機 Docker Desktop 的連線來源是閘道 IP（172.x.0.1），也在信任網段，那種演算法會一路採用使用者偽造的位址 | 設得比實際層數多，多出來那一層就是使用者自己寫的值：連線來源在信任網段的人（在主機上直接連 web 容器的埠、或同一個 edge 網路上的其他容器）可以每次換假位址拿新額度。API 也接在 edge 網路（給 SOP 助理讀報表），edge 上的容器直接打 API 本來就能偽造，信任範圍等於「同一台主機上自己的容器」 |
| nonce 由後端發（`POST /api/auth/entra/nonce`），格式 `隨機 id.到期時間.HMAC`，10 分鐘有效；前端交給 MSAL，Entra 原樣寫進 ID token；換 token 時驗 HMAC、到期，最後才記成用過（記到到期為止） | 一張 ID token 只能換一次本系統的 token：外流的 ID token（log、瀏覽器記錄、被 XSS 拿走）不能重放。用 HMAC 簽，發出去不用存，只有「用過的」要記；子金鑰從 `Auth:SigningKey` 導出（HMAC 一次），不跟 JWT 共用同一把。所有其他檢查都過了才作廢，偽造的 token 沒辦法搶先用掉別人的 nonce；MSAL 在瀏覽器端也會比對同一個 nonce | 用過的 nonce 記在記憶體：API 重啟後 10 分鐘內的舊 token 可以再換一次；多實例要改放資料庫或 Redis（見〈多個 API 實例〉）。nonce 沒有綁瀏覽器，擋的是重放，不是「把別人的登入結果塞給你」 |
| 帳號以 `oid`＋`tid` 對應（`APP_USERS` 的 `ExternalProvider`、`ExternalTenantId`、`ExternalSubject` 三欄唯一），帳號名稱是 `entra-<oid>`；不用 email 或 UPN | email／UPN 會改名，也會在人離職後指派給新人，拿它當身分會讓新人繼承舊人的複判紀錄；`oid` 在租用戶內固定不變。帳號名稱就是複判紀錄的 `ReviewedBy`，用 `oid` 產生才不會跟著改名變動 | 帳號名稱看不出是誰，畫面與報表靠顯示名稱（每次登入以 Entra 的 `name` 更新）；同一個人換租用戶算新帳號 |
| 角色只採信主租用戶：單一租用戶就是 `Entra:TenantId`；多租用戶要另外設 `Entra:HomeTenantId`（必須在允許清單裡），`tid` 不是主租用戶的人一律檢視者，不看 App Roles 也不看 oid 對照；沒設 `HomeTenantId` 時多租用戶下所有人都是檢視者。規則在 Domain 的 `ExternalAccounts.Plan` | App Role 是「token 所屬租用戶」的管理員指派的：允許清單只決定誰能登入，不代表信任對方決定誰是品管，別家公司的管理員可以替自己的人指派 `AOI.QA`。oid 也只在同一個租用戶裡唯一。多租用戶模式原本沒有「哪個是自己」的概念，所以新增一個設定；沒設的時候選最安全的「全部檢視者」，而不是猜一個 | 其他子公司的品管要升權限，只能請主租用戶邀請他們成為來賓（來賓的 `tid` 是主租用戶），或改成各自部署 |
| 第一次登入自動建帳號、預設檢視者（最低權限）；角色每次登入重新決定：token 的 App Roles 對得上 `Entra:RoleMap`（預設 `AOI.QA=Qa`）就用它（多個取最高），沒有的話看 `Entra:ObjectIdRoles`（oid → 角色），都沒有就是檢視者。規則是 Domain 的純函式 | 不用先在本系統開帳號；誰是品管由 Entra 的角色指派決定，在公司的帳號管理流程裡就能調整，離職、調單位拿掉角色，下次登入就降級。用 App Roles 而不是群組：群組 claim 是群組的 GUID，人一多 token 會放不下（超過 200 個群組改成 overage 連結），App Roles 只放這個應用程式的角色名稱。例外對照只收 oid、不收 email／UPN／`preferred_username`：Microsoft 明說這些不能拿來授權（會改名、會被回收給新人，來賓帳號的 email 是對方組織填的），設定檢查看到不是 GUID 就讓 API 起不來 | Microsoft 登入的人不能在本系統手動調角色（會被下次登入蓋掉）；App Role 名稱分大小寫，設定打錯字的效果是「大家都是檢視者」 |
| 用 Microsoft 帳號建立的帳號沒有密碼（`PasswordHash` 是 null），帳號密碼登入一律拒絕 | 帳號不存在時拿來比對的替身雜湊剛好是 viewer 的，只看「比對成功」的話，對 `entra-<oid>` 輸入 `demo-viewer` 就能登入別人的帳號；整合測試有這一條 | `PasswordHash` 改成可為 null，舊程式碼讀它時要處理 null |
| Microsoft 登入任何一種失敗（未啟用、簽章、`aud`、`iss`、過期、access token、metadata 抓不到）都回 401、訊息相同，原因只寫 log | 不告訴對方是哪一關沒過，對方就沒辦法一關一關試；維運從 log 看得到是設定錯（例如 `aud` 對不上）還是 token 有問題 | Microsoft 連不上時使用者看到的也是「登入失敗」，要看 log 才知道是 Entra 的問題 |
| 前端用彈出視窗登入（`loginPopup`），彈出視窗回到獨立的 `/redirect.html`（MSAL v5 的 redirect bridge，用 BroadcastChannel 把結果交回主視窗）；登出時清掉 MSAL 在這個分頁的快取 | 主畫面不用整頁跳走再回來，也不用在 Vue 掛載前處理回呼；回呼頁不載入 Vue，網址裡的授權碼不會被路由改掉。Nginx 對這一頁送 `Cache-Control: no-store`，而且不能加 `Cross-Origin-Opener-Policy`。登入頁一打開就先建好 MSAL、先拿 nonce，按下按鈕時盡快開視窗，瀏覽器才不會擋。清快取是避免下一個用同一分頁的人，從 MSAL 快取拿到上一個人的帳號與 token | 彈出視窗可能被瀏覽器擋（畫面會提示）；多一個要在 Entra 登記的 Redirect URI；登入狀態過期被踢回登入頁時不會清 MSAL 快取（只有按登出才清，關掉分頁也會清掉） |
| client id、authority 由 `GET /api/auth/config`（不用登入）提供，不寫進前端 build；MSAL 用動態 import，只有啟用時才下載；讀不到設定（5xx、連不上）時登入頁顯示「Microsoft 帳號登入暫時無法使用」 | 同一個前端映像可以接不同租用戶、或完全不接；改設定只要重啟 API。沒啟用的部署不會多下載 MSAL。讀不到設定時不默默藏起按鈕，不然使用者會以為公司沒開 Microsoft 登入 | 登入頁多一個請求 |
| 有設定 `Entra:ClientId` 才啟用；ClientId 正規化成小寫 GUID（大寫、前後空白、大括號都可以）再比對 `aud`、回給前端；啟用時 ClientId、TenantId 不是 GUID、TenantId 是 `common`、多租用戶沒列允許的租用戶、列了個人帳號的租用戶、角色或 oid 對照表寫錯，都讓 API 啟動失敗（`ValidateOnStart`，列出每個原因） | 跟 Gemini、webhook 一樣：沒設定是「功能停用」，設錯是部署錯誤，啟動時就擋下比使用者登入時才失敗好查 | — |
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
| 處理中超過 60 秒（模型逾時的兩倍）視為中斷：worker 自動接手，人也可以按「重新初判」（重新排隊）；排隊中的不能按重試。處理中卻沒有開始時間的舊資料（加欄位前就停在處理中的列）也當成卡住 | 程序在等模型時重啟，那張不會永遠卡在處理中；排隊中的本來就會被處理，再按只是插隊。SQL 的 `<=` 會排除 NULL，查詢要另外寫 `IS NULL` 才跟 Domain 的判斷一致 | 重啟後那張要等 60 秒才被接手。程序要結束時正在等的那張不記成失敗（留在處理中等接手），避免關機被誤記成「模型逾時」 |
| 每一輪排隊最多被 worker 取走 3 次（`AiAttempts`），第 4 次直接記成失敗、不再呼叫模型；人按「重新初判」後重新計次。讀檔失敗（不見了、沒權限、I/O 錯誤）直接記成失敗 | 每次都在半路中斷（例如寫回資料庫一直失敗、或呼叫完模型才掛）的影像，不設上限會每 60 秒重來一次，每次都燒模型額度 | 3 次是經驗值；連續幾次重啟剛好都遇到同一張，那張會被誤記成失敗，要人按重試 |
| 失敗不自動重試，維持「人按重新初判」 | 失敗多半是 503、額度用完或格式不對，自動重試只會更快把額度打完；要不要重試留給人判斷 | 晚上沒人時失敗的影像會一直停在失敗 |
| 收件夾用輪詢（每 5 秒），不用 `FileSystemWatcher` | Docker Desktop 從 Windows 掛進容器的資料夾、網路磁碟都收不到檔案變更事件，輪詢在哪裡都可靠；「一批檢測完才吐一份檔」的情境，幾秒延遲無所謂 | 檔案多時每輪要列目錄；延遲最多一個輪詢間隔加 3 秒的穩定時間 |
| 檔案寫完才處理：暫存副檔名（`.tmp`、`.part`…）不處理；正式檔名要大小與修改時間連續 3 秒沒變，Windows 上還要能不共用地開啟 | 機台先寫暫存檔再改名是最可靠的約定（改名是原子的）；沒照約定的機台也不會被讀到寫一半的檔案 | 寫得很慢（超過 3 秒沒動又繼續寫）的檔案仍可能被讀到一半；Linux 沒有強制鎖，只能靠時間判斷 |
| 自動匯入、而且每一列都沒錯的檔案才存內容雜湊（`SourceFileSha256`，唯一）；處理前先查，完整匯入過的只搬檔、不再匯入。有錯誤列的檔案不存 | 程序在「寫進資料庫」與「搬走檔案」之間中斷，重啟後同一個檔案還在收件夾，不能再多一筆匯入紀錄。有錯誤列的檔案，修好原因（例如新機台建進系統）後同一份內容要能再匯入一次：資料列本來就有唯一鍵去重，已經進去的列會被略過，重丟是安全的 | 沒有錯誤列的檔案，同樣內容只會匯入一次（本來也全部都是重複列）；有錯誤列的檔案在「寫進資料庫」與「搬走」之間中斷的話，重啟後會再匯入一次，多一筆 0 列的匯入紀錄 |
| 一次處理一個檔案，CSV 先、影像後；與網頁上傳撞在一起（409）就留著下一輪再試 | 同時丟進來的幾個檔案不會互相搶同一批資料；影像要先有面板才接得上 | 一個大檔會擋住後面的檔；沒有平行處理 |
| 一列都用不了（標題錯、每列都錯）才搬到 `failed`，部分錯誤照常匯入、搬到 `processed`，兩邊都寫報告 | 跟網頁上傳同一套「錯的列略過、其餘照常」；`failed` 裡的是要人處理的整份檔案 | 部分錯誤要看 `processed` 裡的報告才知道 |
| 影像以檔名（面板序號）接到最近一次判 NG 的檢測，上傳者記成 `auto-import`；面板在但都是 OK 的馬上搬到 `failed`，找不到面板時等 10 分鐘（CSV 可能晚到），之後搬到 `failed` | 機台吐影像時只知道序號；重新檢測過的面板接到最新那次 | 序號對應錯（機台檔名寫錯）不會發現；`auto-import` 不是真的帳號，畫面上顯示「機台自動匯入」 |
| 面板序號的格式放在 Domain（`PanelSerial`：英數字與 `.`、`_`、`-`，最多 30 字），CSV 驗證與影像檔名共用；同一片多張的分隔符號用 `#` | 兩邊規則不同的話，`LOT_0001.png` 會被當成序號 `LOT`、接到別的面板；分隔符號選一個序號裡不可能出現的字元，才不會有歧義 | CSV 的序號比以前嚴格（以前只限長度），含空白或其他符號的列會變成錯誤列 |
| 收件夾裡處理不了的檔案（BMP、TIFF 等不收的影像格式、檔名不合規則的影像、0 byte 的檔案）搬到 `failed` 並寫原因；跟匯入無關的副檔名（`.txt` 等）不處理、留在原地；0 byte 的要連續 1 分鐘沒變才算 | 機台丟了卻默默留在收件夾，沒人知道為什麼沒匯入；空檔多等一下，是因為有些機台先建檔、過一下才開始寫 | 收件夾裡放了無關的檔案不會有任何提示 |
| 先搬檔、再寫報告 | 搬檔失敗（被鎖住、被別的實例搬走）時不會留下一份沒有檔案的報告，下一輪重試也不會越積越多 | 中斷在兩步之間的話，檔案已經在 `processed`／`failed`，只少了報告 |
| AI 只給建議，記在影像上，不動面板的複判狀態 | 判定責任在人；AI 判錯也不會悄悄改到良率 | 品保還是要每片自己按 |
| 模型的回應當外部輸入處理：Domain 驗證，不合格就記成失敗；呼叫失敗也記成失敗並可重試。畫面只顯示概括的原因（逾時、HTTP 狀態碼、格式不對），服務端的錯誤原文只寫 log | 模型服務常會 503（實測遇過），不該讓上傳失敗或變成 500；錯誤原文可能帶著雲端專案的資訊，檢視者不需要看到 | 不會自動重試，要人按「重新初判」；查細節要看 log |
| 已經有建議的影像不再重跑；重新初判只是把影像重新排進佇列，回 202 | 同一張圖的建議固定下來，一致率統計才有意義。worker 還在等模型時別人按重試、或兩人同時按，只有一個搶得到（其他回 409）。按鈕要不要顯示由後端用伺服器時間算好（`canReassess`），不受瀏覽器時鐘影響 | 換模型後舊圖不會自動重評 |
| 一致率以面板為單位，取最後上傳、且有建議的那張影像，對照面板目前的複判結果；複判畫面對照的也是同一張 | 一片面板最後只有一個人的判定；補拍的通常比較清楚。依上傳時間而不是初判時間：舊圖晚一點才重新初判成功，不代表它比較新 | 改判過的面板用改判後的結果比，看不出「AI 是否影響了第一次判斷」 |
| 初判評估依「AOI 判的缺陷類型」分組，混淆矩陣以「真不良」為陽性；缺陷類型只在 AI 與人都判真不良時，拿 AI 猜的類型跟機台的比 | 人複判只決定真不良或誤判、不改類型，能分組的只有機台的類型；人判誤判時機台的類型本身就不成立，AI 說誤判時沒有類型，這兩種比類型沒有意義 | 「人覺得是哪一種缺陷」沒有記錄，AI 的類型只能跟機台比，不能跟人比 |
| 信心門檻固定 0.5、0.7、0.9，各列「達到門檻的片數」與「其中一致的片數」；圖表畫片數不畫百分比 | 要回答的是「信心多高的建議可以參考」：門檻越高涵蓋越少、留下的越準，兩個數字要一起看；片數在樣本少時也不會誤導 | 門檻不能自己設；模型報的信心沒有校準，0.9 不代表九成會對 |
| 分母不到 30 片時，API 的 `rate` 回 null、畫面只寫「幾片裡幾片」；規則在 Domain（`SampleRate.Of`），一致率（`/api/reports/ai-agreement` 的 `agreementRate`）也用同一條 | 3 片裡 2 片寫成 66.67% 看起來很精確，其實換一片就差 33 個百分點；擋在 Domain，MES 透過 API 拿也不會拿到誤導的比例 | 30 是經驗值，不是統計檢定 |
| 一致率與初判評估共用同一個取圖規則（`AiAgreement.LatestReviewedPerPanel`）與同一個查詢 | 兩張報表的「片數」才對得起來 | 改規則會同時影響兩邊（這正是要的） |
| 告警規則以「機台 × 台灣日期」為單位：實際良率低於門檻（當天至少 N 片）、誤判率比前 7 天高出 N 個百分點（當天與基準都至少 N 片已複判）；規則是 Domain 的純函式，輸入跟報表同一份 bucket | 產線看的就是「哪台機台哪天出事」；片數門檻擋掉「3 片壞 1 片就是 67%」的雜訊；跟報表同一份資料、同一套良率公式，告警的數字跟報表對得起來 | 沒做滾動區間（例如「最近 4 小時」）；剛匯入時待複判算不良，實際良率告警其實是 AOI 良率告警 |
| 匯入完成、複判完成之後才評估，只評估有變動的機台日 | 告警要反映剛寫進去的資料；誤判率只會在複判後改變，所以複判也要評估；只看變動的日子，不必每次掃全部 | 評估是同步的，匯入與複判的請求多一次 bucket 查詢（範圍是當天加前 7 天）；改判、補判舊日子不會回頭評估「後面幾天的基準」 |
| 同一個事件（規則、機台、日期）只記一次：`YIELD_ALERTS` 有唯一索引，評估時先查、撞到唯一索引就當成別人記了 | 同一天會匯入好幾次、複判好幾十次，不能每次都通知；兩個匯入同時判斷出同一件事也只記一筆 | 同一天良率回升又跌破不會再通知；門檻改了也不會對已記錄的事件重送 |
| 通知用 outbox 模式：匯入只寫一列「待送」，背景 worker 送 webhook；失敗記原因、隔 30 秒起每次加倍重試（上限 10 分鐘），5 次後放棄；對方回 4xx（408、429 除外）代表明確拒收（網址錯、格式不收），重送也一樣，直接放棄；取走時先推一個 30 秒的租約，`Attempts` 是併發權杖；次數用完時（含每次都在送到一半中斷、沒來得及記失敗）取走就直接記成放棄 | webhook 慢或掛掉不能拖住匯入、更不能讓匯入失敗；狀態在資料庫，程序重啟後沒送的會繼續送；租約讓送到一半掛掉的那則之後還會再送 | 至少送一次（at-least-once）：送成功但寫回前掛掉，接收端會收到重複的；放棄後要人看報表頁的紀錄 |
| 評估本身失敗（例如資料庫剛好斷線，含複判後查機台代碼那一步）只記錯誤 log，不讓匯入或複判失敗；沒設定 webhook 時連查都不查 | 資料已經寫進去了，告警是附帶功能；回 500 會讓人以為匯入沒成功而重傳 | 那一次的事件可能漏掉，要等同一天下次有匯入或複判才會再評估；只能從 log 發現 |
| 送 webhook 的 HttpClient 關掉請求 log（`RemoveAllLoggers`），appsettings 也把它的分類調到 Warning | HttpClient 預設用 Information 記下完整網址，只遮 query string；Slack 的密鑰在路徑裡，會整段寫進 log。整合測試用收所有等級的 logger 確認 log 裡沒有網址 | 送 webhook 的請求沒有 HttpClient 的計時 log，要看送出狀態只能看 `YIELD_ALERTS` |
| payload 只有 `{"text": "..."}`；先序列化成字串再送（帶 Content-Length） | Slack 與 Discord（`/slack` 端點）直接吃，大部分 incoming webhook 都相容；用 `PostAsJsonAsync` 會變成 chunked 串流，實測簡單的接收端（Python `http.server`）讀到空內容 | 沒有 Slack Block Kit、Teams Adaptive Card 等格式化；Teams Workflows 要自己改流程 |
| 沒設定 `Alerts:WebhookUrl` 時整個停用（不評估、不記錄、worker 不啟動）；網址格式錯或門檻不合理則啟動失敗 | 不用告警的部署完全不受影響；設錯是部署錯誤，啟動就擋下比靜靜不通知好查 | 停用期間發生的事件之後補設網址也不會補送 |
| 告警的台灣日期用 `DateOnly`；Oracle provider 存成 `NVARCHAR2(10)`（ISO 字串），SQL Server 是 `date` | 不用另外寫轉換；ISO 格式的字串排序、比較都正確 | 兩邊欄位型別不同，直接下 SQL 查時要注意 |
| 沒設定 `Gemini:ApiKey` 也能啟動；`Gemini:Endpoint` 設錯（不是 http／https 完整網址）則啟動失敗 | 金鑰是選用的，沒有金鑰時影像照樣能存、能看；網址設錯是部署錯誤，啟動時就擋下比每次上傳才失敗好查 | 狀態記成「沒設定」，之後補了金鑰要手動重新初判 |

## 多個 API 實例

目前假設只跑一個 API 容器。背景服務在多個實例同時跑時的行為：

| 部分 | 多實例時 | 要怎麼改 |
|---|---|---|
| AI 初判佇列 | 正確性沒問題：取走與寫回都有併發權杖，兩個 worker 搶同一張只有一個成功，搶輸的換下一張。效率差：大家都查「最早排隊的那一張」，同一時間多半撞在同一張，搶輸的白查一次；一個實例的上傳只叫得醒自己的 worker，其他實例要等 15 秒輪詢 | 改成 `SELECT ... FOR UPDATE SKIP LOCKED`（Oracle）／`WITH (UPDLOCK, READPAST)`（SQL Server）一次領一批，各領各的；量再大就換成真的訊息佇列（RabbitMQ、Azure Service Bus），資料庫只存結果 |
| 中斷的工作 | 一個實例在等模型時掛掉，其他實例 60 秒後自動接手（靠時間判斷，不需要知道對方死了沒） | 不用改；但 60 秒要大於任何一次模型呼叫可能花的時間，換成更慢的模型要一起調 |
| 收件夾 | 不會重複匯入：檔案雜湊與資料列都有唯一索引，後寫的那個被擋下、下一輪看到「匯入過」只搬檔。但大家都在掃同一個資料夾、同一個檔案會被好幾個實例讀，搬檔時晚一步的會遇到「檔案不見了」，記一筆警告、下一輪就沒了 | 只讓一個實例開自動匯入（其他實例不設 `Inbox:Path`），或先用原子的改名把檔案「認領」到自己的處理中資料夾再處理 |
| 檔案穩定判斷 | 每個實例自己記「上一輪看到的大小」，互不影響 | 不用改 |
| 告警評估 | 不會重複記錄：（規則、機台、日期）唯一索引擋下後寫的 | 不用改 |
| 登入限流 |  每個實例各自計數，實際上限是「每分鐘 30 次 × 實例數」 | 改用 Redis 之類共用的計數，或在反向代理（Nginx 的 `limit_req`）統一限流 |
| 告警送出 | 不會同時送兩次：取走時 `Attempts` 是併發權杖；但送成功、寫回前掛掉，租約到了另一個實例會再送一次（本來就是 at-least-once） | 接收端要能容忍重複；要更強的保證就要接收端支援冪等鍵 |
| Microsoft 登入的 nonce | 用過的 nonce 記在各實例的記憶體：同一張 ID token 送到兩個實例可以各換一次；HMAC 子金鑰從共用的 `Auth:SigningKey` 導出，A 發的 nonce B 驗得過 | 「用過的 nonce」改記在資料庫（唯一索引擋第二次）或 Redis（`SET NX` 加到期時間） |

## 驗證方式

- `dotnet test`：Domain 147 個單元測試；API 專案 204 個（136 個整合測試＋8 個影像儲存的路徑檢查＋26 個收件夾檔名與穩定判斷＋26 個 Entra 的 issuer 規則與設定檢查＋1 個信任網段解析＋7 個 webhook 拒收判斷），共 351 個。告警的整合測試把 webhook 換成假的 HTTP handler、時鐘換成可以快轉的，檢查通知內容、Content-Length、同一事件不重送、失敗後重試、4xx 直接放棄、複判後誤判率升高、沒設網址時停用。AI 初判與自動匯入的整合測試跑真的背景服務：上傳後輪詢到結果出來、在資料庫直接留一張「排隊中」或「處理中 61 秒」的影像模擬重啟、收件夾用暫存資料夾實際丟檔。Gemini 在整合測試裡換成假的 HTTP handler，不打真的 API。整合測試預設起 SQL Server，`AOI_TEST_DATABASE=Oracle` 改起 Oracle；同一套測試兩邊都要過，才敢說「兩種資料庫都支援」。
- Microsoft 登入：整合測試用本地產生的 RSA 金鑰簽假的 ID token，OIDC metadata 換成固定的設定（`StaticConfigurationManager`），或用假的 HTTP 端點餵給真的 `ConfigurationManager`，不連 Microsoft；涵蓋正確、錯 `aud`、錯 `iss`、別的租用戶、個人帳號租用戶、多租用戶的 `{tenantid}` 範本與允許清單內外、過期、簽發太久、簽章錯、竄改、`alg: none`、alg confusion、access token 冒充（`scp`、`idtyp`、`azp`、`appid`）、沒有 nonce、偽造／竄改／過期的 nonce、同一張 token 換兩次、亂填 `kid`、Microsoft 連不上與冷卻、未啟用、第一次登入建帳號、再次登入沿用、App Role 與 oid 的角色對應與降級、多租用戶時其他租用戶帶 `AOI.QA`／列在 oid 對照表都仍是檢視者、四個請求同時第一次登入、Microsoft 帳號不能用密碼登入、設定錯誤時啟動失敗。`ConfigurationManager` 在沒成功抓過時每次都重抓，是用測試量出來的（不是讀文件假設的）。`EntraSignIn` 的 Down 第一版在 Oracle 有 Microsoft 帳號時會失敗（`PasswordHash` 改回 NOT NULL 時有 NULL，ORA-02296），而且 Oracle 的 DDL 自動 commit，失敗時前面刪掉的欄位與索引回不來、migration 紀錄還在，資料庫停在半套；修正後 Down 第一步先把 NULL 填成 `AA==`（不能填空字串：Oracle 的 `''` 就是 NULL），整合測試實際跑「建 Microsoft 帳號 → 回滾 → 升級」。MSAL 預設把授權碼放在網址的 `#fragment`（讀過 msal-browser 5.31.2 的預設設定），不會送到 Nginx；`/redirect.html` 仍然關掉 access log。在 Oracle 跑時抓到一個既有的問題：示範帳號是用指定的 Id 種進去的，Oracle 的 identity 不會跟著往後跳，執行期第一次新增帳號會撞主鍵（SQL Server 會自己調整，所以只在 Oracle 出現）；`EntraSignIn` migration 用 `START WITH LIMIT VALUE` 把 identity 調到最大值之後。
- 效能：Oracle 與 SQL Server 各灌 100 萬筆，量常用查詢在調整索引前後的時間與讀取量，見〈資料庫效能〉。
- CI：build＋全部測試（兩種資料庫各一次）；另一個 job 用 SQL Server 服務容器套 migration，登入後匯入範例 CSV 並檢查報表內容。兩個都過才建置映像。
- 自動匯入與背景初判（Oracle 的 compose，模型 `gemini-3.1-flash-lite`）：把 `samples/aoi-20261213.csv`（已匯入過）、`samples/aoi-with-errors.csv` 與一份新檔、一張以面板序號命名的影像用 `docker compose cp` 丟進收件夾，5 秒內全部搬進 `processed`：舊檔報告「重複略過 1500」、有錯的檔案列出 4 行原因、新檔匯入 4 列並列出 1 行錯誤，影像接到那片 NG 面板、由 worker 初判成刮傷（約 2 秒）。網頁上傳一張影像 72 ms 回 201，1 秒後是處理中、2 秒後拿到建議。
- 良率告警（Oracle 的 compose，`--profile webhook-demo` 的假接收端）：丟進收件夾一份 AOI-03 120 片、15 片 NG 的檔案，接收端印出「實際良率 87.50%（120 片，待複判 15 片暫算不良），低於門檻 92.00%」。第一次實測接收端收到空內容，查出是 `PostAsJsonAsync` 用 chunked 送、沒有 Content-Length，改成先序列化再送並補了測試。把接收端停掉後用網頁上傳另一天的檔案：匯入回 200，告警記下「連不上 webhook」、第 1 次；接收端再起來，約 30 秒後第 2 次送成功。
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
- 兩個人同時匯入內容重疊的檔案時，兩邊都先查到「資料庫還沒有」，後寫入的那份被唯一索引擋下、整個交易回滾，API 回 409 請對方重新上傳（重傳時已存在的列會被略過）。沒有自動重試，也沒有用鎖讓匯入排隊：這種情況少見，資料靠唯一索引保證不會重複。寫入前會依唯一鍵排序，讓同時匯入的請求用相同順序取鎖以避免死結；但「順序不同的重疊檔案同時匯入」沒有實際測過，萬一還是死結，被選為犧牲者的那個請求會被 `catch (DbUpdateException)` 接住、回滾後重查：查到別人已寫入就回 409，沒查到才是 500（依程式推論，未實測）。整合測試同時送 6 份相同的 400 列檔案，檢查每一份不是 200 就是 409、最後資料庫剛好 400 筆。

**登入與權限**
- 示範帳號與密碼寫在 migration 的種子資料裡，是公開的。沒有帳號管理畫面、改密碼、登入失敗次數限制。
- Microsoft 登入只用模擬的 token 與 metadata 測過（整合測試），還沒有接過真的 Entra 租用戶。
- 在 Entra 停用帳號或拿掉 App Role，要等本系統的 token 過期（最多 8 小時）或重新登入才生效；沒有接 Entra 的登出通知（front-channel logout）或持續存取評估（CAE）。
- 本系統登出會清掉 MSAL 在這個分頁的快取，但不會登出 Microsoft；下次按「使用 Microsoft 帳號登入」時會要求選帳號（`prompt=select_account`），同一個瀏覽器裡已經登入的 Microsoft 帳號可以直接選。
- `EntraSignIn` migration 回滾時，Microsoft 登入建立的帳號會被填上永遠比對不到的密碼雜湊（等於停用），外部身分欄位刪掉；再升級回來後，同一個人用 Microsoft 登入會因為帳號名稱 `entra-<oid>` 已經存在而失敗，要先手動處理那一列。回滾與升級在兩種資料庫都有整合測試。
- 多租用戶時只有主租用戶（`Entra:HomeTenantId`）的人能當品管；其他允許的租用戶都是檢視者，在本系統也沒有手動調整的方法。
- 用過的 nonce 記在 API 的記憶體：重啟後，10 分鐘內換過的 ID token 可以再換一次；多個實例時各記各的。
- Microsoft 登入的人角色由 Entra 決定（App Roles，例外用 oid 對照表），不能在本系統手動調；不看群組。
- 登入時才抓 OIDC metadata：第一次登入時連不上 Microsoft，那次登入回 401，之後 30 秒內的 Microsoft 登入都直接 401（冷卻），log 記錄原因。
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
- 收件夾檔案的報告只寫在檔案旁邊，網頁上看得到匯入紀錄（來源「自動匯入」），看不到 `failed` 裡的檔案；整份失敗的檔案仍會留下一筆 0 列的匯入紀錄，修好後重丟會再多一筆。
- 跟匯入無關的副檔名（`.txt`、`.docx` 等）留在收件夾、不寫報告，也不會提示。
- 影像只靠檔名的序號對應面板，同一序號重新檢測過時接到最近一次判 NG 的那筆；影像先到、10 分鐘內 CSV 都沒來的，會搬到 `failed`，要人重新丟一次。
- 檔案被別的程式鎖住、沒有讀取權限時，每一輪記一筆警告、留在收件夾，不會自己搬到 `failed`。
- 只有一個實例時才保證「同一個檔案只被一個程序處理」，多實例見〈多個 API 實例〉。

**良率告警**
- 只有「某機台某日」兩條規則，沒有滾動區間、沒有依產線或缺陷類型的規則；門檻是全部機台共用的設定，不能每台不同。
- 同一事件只通知一次，之後惡化或改善都不會再通知，也沒有「恢復正常」的通知。
- 評估在匯入與複判的請求裡同步做；評估失敗只記 log，那一次可能漏掉。改判舊日子不會重算後面幾天的「基準」。
- 送出是 at-least-once，接收端可能偶爾收到重複的；5 次都失敗就放棄，只能在報表頁看到，沒有其他提醒。
- 告警紀錄沒有確認（ack）、指派或關閉的流程，報表頁只列最近 20 筆。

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

**未來方向**：帳號管理、CSV 串流匯入、多個 API 實例（佇列改用 `SKIP LOCKED` 或訊息佇列）、部署到雲端。
