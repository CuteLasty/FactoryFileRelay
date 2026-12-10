# FactoryFileRelay 首版實作計畫

Windows 打包及驗收見 [部署說明](deployment.md) 與 [ADR 0011](adr/0011-bundled-rclone-windows-installer.md)。

更新日期：2026-12-10

## 目前狀態與下一步

隔離 Drive 驗收使用測試主機的 `C:\Test\FactoryFileRelay\cfg\rclone.conf`，remote 為 `factory-drive:`，範圍限 FileRelayTest 的專屬子目錄。

| 工作 | 狀態 | 下一個驗收關卡 |
| --- | --- | --- |
| 階段 1 至 4 | 基礎功能已完成，RC 已通過離線與隔離 Drive 驗收 | 新清單路徑的 RC 讀寫隨協定重驗 |
| 階段 5、6、8 | Base Folder 清單已在 FileRelayTest 通過單檔發布、落地、清理及重跑驗收。CLI 固定採用該格式 | 同步升級配對服務並移除舊 YAML 模式欄位 |
| 階段 7 與 Windows 安裝 | 原 SCM 接收啟停及重啟對帳、新版 LocalSystem 續期與無人登入開機上傳已驗證。使用者確認 WinForms 首次授權及新版接收服務驗收通過 | 隔離驗收完成 |
| OAuth 公開資訊 | 網站原始碼與 Google 網站驗證檔已提交，等待 Google 品牌驗證 | 依使用者決定，本次略過；收到 Google 結果後再確認正式 URL 與審查狀態 |

同層清單已通過離線與隔離 Drive 單檔端到端驗收，CLI 已固定採用同層清單。接收清理設定另需 `baseFolderId`。新版接收服務已由使用者確認通過。更大負載與部署排程維持在本次驗收範圍之外。

## 共同完成條件

- 每階段都從儲存庫根目錄執行 `dotnet build`、`dotnet test` 及 Git 空白檢查。階段 1 建立可供兩個 .NET 指令直接使用的單一根目錄方案，後續保持既有測試通過。在 `docs/progress.md` 記錄命令、結果、尚未驗證的事項與待決項目。
- 預設測試使用本機暫存目錄、假時鐘與替身，無須 Drive 帳號。實際 RC／Drive 測試另行啟用，只用核准的隔離環境與測試資料。模擬驗收通過不等同於完成真實 Drive 驗收。
- 階段前置條件未滿時，可完成其他獨立驗證，受阻行為留待定案。未確認的 Hash 取得方案、來源移動細節、重試耗盡後重新排程、正式服務環境與 OAuth 發布方式均以此規則處理。

## 1. Walking skeleton

**狀態：已完成（2026-12-06）。** 驗證紀錄見 [progress.md](progress.md)。

- **Goal**：建立最小可編譯、可執行及可測試的 C#／.NET 10 方案。
- **Files expected to change**：根目錄方案檔、`src/` 最小 CLI 專案、`tests/` 測試專案、`README.md`、`AGENTS.md`、`docs/progress.md`。
- **Preconditions**：具備可用的 .NET 10 SDK，可還原選定的測試工具。
- **Implementation tasks**：新增最小 CLI 入口及可由測試呼叫的啟動路徑，記錄 SDK 與根目錄命令，忽略建置產物。
- **Tests**：一個離線啟動煙霧測試，加上共同建置與測試檢查。
- **Acceptance criteria**：兩個 .NET 命令成功且至少執行一項測試，CLI 能啟動並正常退出。
- **Risks**：SDK 或測試依賴無法取得時，先解決工具鏈。
- **Explicitly excluded work**：設定解析、資料庫、掃描、傳輸、服務註冊及外部連線。

## 2. 任務設定與掃描

**狀態：已完成。** 驗證紀錄見 [progress.md](progress.md)。

- **Goal**：離線識別各產品可處理的新照片，覆蓋 FR-02、FR-03 的掃描部分。
- **Files expected to change**：`src/` 設定、路徑與掃描模組，`tests/` 對應測試，範例 YAML、`docs/progress.md`。
- **Preconditions**：階段 1 通過。實作前確認所採用的篩選語法、規則衝突語意與等待判定；未定細節不視為已採納的預設值。
- **Implementation tasks**：載入多任務 YAML、驗證任務及目錄邊界，以可注入時鐘掃描相對路徑並套用已確認的等待與篩選規則。拒絕可辨識的路徑逃逸或設定衝突。
- **Tests**：多任務、巢狀資料夾、排除規則、等待邊界、無效設定、重複路徑及越界連結。
- **Acceptance criteria**：測試只列出符合條件的相對路徑，產品任務彼此隔離，掃描不改動來源。
- **Risks**：時間戳精度與檔案系統大小寫差異；等待只能降低讀到寫入中檔案的機率。
- **Explicitly excluded work**：上下載、持久化、設備協定與未定的篩選行為。

## 3. 本機狀態與單機互斥

**狀態：已完成。** 驗證紀錄見 [progress.md](progress.md)。

- **Goal**：先獨立驗證 ADR 0001 的持久化、工作識別與共用程序鎖。
- **Files expected to change**：`src/` 核心狀態、SQLite、Host 鎖定模組，`tests/` 狀態與多程序測試，`docs/progress.md`。
- **Preconditions**：階段 1 通過，並採用與階段 2 一致的任務識別。
- **Implementation tasks**：保存上傳、落地與清理意圖和結果，設唯一約束；讓不同啟動入口共用同一狀態與互斥範圍。使用替身提供操作結果。
- **Tests**：重開 SQLite 後讀回狀態、拒絕重複工作、第二個程序被擋下、狀態不可用時停止。
- **Acceptance criteria**：重啟可區分已完成、進行中及待查工作，第二個程序不能同時處理。
- **Risks**：CLI 與未來 Service 身分可能對工作目錄或鎖有不同權限。
- **Explicitly excluded work**：真實 Drive 對帳、跨機鎖、換機恢復及服務註冊。

## 4. RC 能力驗證與轉接器

**狀態：隔離 Drive 正常操作、改名結果遺失、上傳及完成清單的 RC 呼叫取消與對帳，以及專用 rclone 在上下載途中終止並重啟均已驗收。** 詳見 [progress.md](progress.md) 與 [ADR 0004](adr/0004-transfer-integrity.md)。

- **Goal**：驗證 RC 基礎操作、目錄改名及 Size／Hash 能力，讓傳輸流程依賴可測的介面。
- **Files expected to change**：`src/` RC 轉接器，`tests/` 假 RC 與隔離整合測試，`docs/progress.md`，必要時依驗證結果更新架構或 ADR。
- **Preconditions**：階段 1 通過。實際驗證需有核准的 rclone／Drive 測試設定。Hash 驗證契約未採納前，只做能力探測及測試替身。
- **Implementation tasks**：實作已確認的健康檢查與檔案操作邊界；在隔離環境探測列舉、上下載、整個資料夾改名、大小與可比較 Hash、清理和逾時後查詢。
- **Tests**：離線覆蓋連線中斷、操作失敗或結果未知。另記錄目標環境的改名可見性及 Hash 能力。
- **Acceptance criteria**：離線 build／test 通過。真實批次傳輸須在隔離 Drive 驗證完成清單讀寫與完整性契約；改名能力保留供舊協議對帳。
- **Risks**：RC 回應與實際操作結果可能不同，遠端 Hash 或目錄改名行為可能不符預期。
- **Explicitly excluded work**：正式 Drive 授權、未採納的 Hash 備援策略、真實客戶資料與自動清理。

## 5. 上傳批次與發布

**協定更新已通過單檔隔離驗收。** Base Folder 第一層清單的上傳、接收、清理與重跑已依 [ADR 0013](adr/0013-base-folder-completion-manifest.md) 在隔離 Drive 驗證。

**狀態：已完成。** RC 逐檔上傳、完整性、完成清單發布與選用來源刪除已驗收。來源清理中斷恢復與變動保留亦已離線驗收。

- **Goal**：工廠端可在產品 Base Folder 第一層寫入 `<timestamp>.txt`，發布已驗證的整批檔案。
- **Files expected to change**：`src/` Upload、批次狀態與來源處理模組，`tests/` 發布及恢復測試，`docs/progress.md`。
- **Preconditions**：階段 2、3、4 的介面可用。真實 Drive 須通過完成清單讀寫與完整性驗證。
- **Implementation tasks**：固定批次成員與時間戳，保留相對子目錄，逐檔上傳並驗證。整批成功後保存發布意圖，再寫入完成清單。以原批次與清單恢復，結果不明則待查。來源預設保留，明確設定刪除時須確認發布成功且來源未變動。
- **Tests**：巢狀照片、批次內單檔失敗、完成清單寫入結果遺失、重啟去重、來源未變動及刪除資格。
- **Acceptance criteria**：批次維持原名，完整批次只發布一次。失敗或不明狀態不得刪除來源。
- **Risks**：發布後清理來源可能使 Drive 暫時成為唯一副本；重試不得覆寫已發布批次。
- **Explicitly excluded work**：下載及未確認目的地與錯誤規則的來源移動。

## 6. 下載、同名處理與中繼清理

**狀態：RC 下載、Rename、單輪 CLI、多任務隔離、資料檔條件清理、完成檔收尾及短效憑證檔入口已通過隔離 Drive 驗收。** Skip、Windows NTFS Overwrite、中繼清理對帳及部分清理後的接收已完成離線驗收。部署帳號下的憑證發行、檔案權限及目錄操作權限待驗收。

- **Goal**：總公司端可驗證交付，或按 Skip 規則略過，然後逐檔清理。
- **Files expected to change**：`src/` Download、同名策略及中繼清理模組，`tests/` 落地與清理測試，`docs/progress.md`。
- **Preconditions**：階段 3、4 可用，可用測試批次獨立驗證；真實傳輸須採納完整性契約。Overwrite 上線前須驗證目標平台安全替換能力。
- **Implementation tasks**：只由產品 Base Folder 第一層的 `<timestamp>.txt` 發現批次，核對同名目錄與遠端成員。驗證暫時未齊時留待下一輪，測試兩種舊格式均被略過。保持子目錄，先保存落地意圖，再以 `.tmp` 下載、驗證後改名。實作 Rename、Skip 及經驗證的 Overwrite。保存交付或略過結果後才排入中繼清理。
- **Tests**：未發布批次被略過、Size／Hash 失敗、同名三種策略、磁碟滿、改名後中斷、刪除回應遺失、發現前完成唯讀對帳，以及指定單檔重新下載且保留舊暫存。
- **Acceptance criteria**：暫存檔驗證前不可成為正式檔。Skip 保留既有檔並清理中繼；續做清理不會再次落地。失敗檔的中繼保留。
- **恢復診斷**：已提供 `download-status`，可離線查詢單一任務的待處理成員、落地階段與重試條件。預設隱藏相對路徑，具體重試由 `download-retry` 重做遠端查核。
- **清理憑證恢復**：隔離 Drive 已驗證憑證遭拒時保留資料與完成檔，原子替換憑證檔後可在同一程序以原 SQLite 狀態接續。外部供應程序跨有效期自動換發及服務帳號權限待驗收。
- **清理憑證到期邊界**：離線模擬在讀取 ETag 後替換憑證並於條件寫入回傳 401。下一次清理須重讀憑證與 ETag，若條件寫入回傳 412，維持衝突結果。
- **供應帳號預檢**：`service-check credential-provider` 可用合成暫用檔驗證憑證目錄的建立與替換能力。供應及接收帳號各自執行預檢後，再驗收實際換發及接續清理。
- **Risks**：本機檔名碰撞、遠端物件歧義及替換失敗可能破壞既有檔案，無法確認物件時禁止刪除。
- **Explicitly excluded work**：未知平台上的不安全替換、遞迴批次刪除、照片內容處理。

## 7. 持續運行、重試與日誌

**狀態：兩端前景週期、受控並行、本機輪替日誌及 Service 帳號預檢入口已驗收，接收輪次的選用自動清理已通過隔離 Drive 驗收。** 隔離主機接收服務的實際 SCM 啟動、停止及重啟對帳已由使用者確認。預定部署帳號的憑證權限與換發仍待驗收。

- **Goal**：把兩端已驗證流程接入週期執行，完成受控並行、RC 自動恢復與 Rolling Log。
- **Files expected to change**：`src/` Host、任務執行器及日誌轉接，`tests/` 排程、重試及日誌測試，`README.md`、`docs/progress.md`。
- **Preconditions**：上下傳可各自離線驗證。啟用目標平台 Service 前須確認作業系統及服務身分。
- **Implementation tasks**：接上掃描間隔與並行上限、共享 CLI／Service 流程、設定式重試和連線恢復。日誌記錄狀態、成功、失敗、耗時及大小，避免記錄敏感資料。
- **Tests**：假時鐘驗證週期和重試預算，驗證工作鍵互斥、RC 斷線及復原、停止後不再取新工作、日誌輪替與敏感資料遮蔽。
- **Acceptance criteria**：多任務持續運作不超過並行上限，連線恢復後接續處理。同一配置下 CLI 與已確認平台的 Service 行為一致。
- **Risks**：重疊掃描或重新排程可能重置重試預算；日誌寫入失敗可能降低可追蹤性。
- **Explicitly excluded work**：主動通知、集中監控、未定的耗盡後重新排程與正式平台安裝。

## 8. 隔離端到端驗收

**狀態：** 隔離案例涵蓋雙任務上傳、完成清單發布、接收、清理、重跑及兩輪積壓，負載已驗收至 100 個 5 MiB 合成檔。接收服務的 SCM 驗收已完成。測試主機已驗證真實過期憑證下保留待清理檔案、由 rclone 向 Google 換發後於同一接收程序接續。更大負載、現場日量與部署排程移出本次驗收範圍。正式供應程序及部署帳號的驗收依部署安排進行。

- **Goal**：在可控環境證明整段流程能取代人工搬檔。
- **Files expected to change**：`tests/` 端到端案例、測試配置範本、`README.md`、`docs/progress.md`，必要時更新既有文件。
- **Preconditions**：前面功能階段通過，實際 Drive 完成清單讀寫、完整性契約、測試帳號、權限與執行平台已確認。
- **Implementation tasks**：用兩端配置與隔離 Drive 跑多產品流程，檢查日誌與狀態，記錄代表性負載與等待時間。OAuth 用途文件目錄可獨立準備已確認內容；公開部署與註冊須等正式位置及權責定案。
- **Tests**：不同產品同名照片、目錄結構、驗證失敗、RC 斷線、兩端重啟、同名及已交付後的清理。預設離線測試繼續通過，真實測試另外記錄結果。
- **Acceptance criteria**：隔離環境手動啟動後可自動完成上傳、發布、下載、落地與清理。清楚列出已驗證範圍與受阻項目。
- **Risks**：測試資料與現場行為不同，代表性用量結果不能外推為未定義的效能保證。
- **Explicitly excluded work**：正式上線、未確認的 OAuth 註冊或發布、一天目標的正式量測門檻及漏收比例。
