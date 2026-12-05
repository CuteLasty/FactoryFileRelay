# FactoryFileRelay 實作進度

更新日期：2026-12-06

## 階段狀態與相依關係

| 階段 | 狀態 | 主要相依 |
| --- | --- | --- |
| 1. Walking skeleton | 已完成 | .NET 10 SDK |
| 2. 任務設定與掃描 | 已完成 | 階段 1及已確認的掃描規則 |
| 3. 本機狀態與單機互斥 | 待實作 | 階段 1；與階段 2 共用任務識別 |
| 4. RC 能力驗證與轉接器 | 待實作 | 階段 1；真實驗證另需核准的 rclone／Drive 測試設定 |
| 5. 上傳批次與發布 | 受前置階段阻擋 | 階段 2、3、4；真實 Drive 接入另需完整性契約 |
| 6. 下載、同名處理與清理 | 受前置階段阻擋 | 階段 3、4；真實傳輸另需完整性契約 |
| 7. 持續運行、重試與日誌 | 受前置階段阻擋 | 上傳與下載流程可離線驗證 |
| 8. 隔離端到端驗收 | 受前置階段阻擋 | 前述功能、測試環境、權限及平台確認 |

## 2026-12-06 — 階段 1：Walking skeleton

完成內容：

- 建立根目錄 `FactoryFileRelay.slnx`，包含 `net10.0` CLI 與 xUnit 測試專案。
- 以 `global.json` 固定 .NET SDK 10.0.303 feature band，啟用 nullable、implicit usings 及 warnings-as-errors。
- 提供可由測試直接呼叫的 `CliApplication.Run`；CLI 可啟動、輸出應用程式名稱並以 0 結束。
- 新增離線啟動煙霧測試、建置產物忽略規則及 README／AGENTS 工具鏈說明。

驗收結果：

- `dotnet restore --ignore-failed-sources`：成功；兩個專案均完成還原。離線建置停用 NuGet 遠端弱點資料查詢，套件版本仍固定。
- `dotnet build --no-restore`：成功，0 warnings、0 errors。
- `dotnet test --no-build --no-restore`：成功，1 passed、0 failed、0 skipped。
- `dotnet run --project src/FactoryFileRelay --no-build`：成功，輸出 `FactoryFileRelay` 並以 0 結束。
- `git diff --check HEAD`：成功，沒有空白錯誤；Git 僅提示部分既有 LF 檔案將在未來寫入時依 Windows 設定轉為 CRLF。

尚未驗證與未解問題：

- 未連接 rclone RC 或 Google Drive；這些不屬於階段 1。
- 階段 2 開始前仍須確認 Include／Exclude 語法、規則衝突語意與等待判定。
- SDK 升級週期、獨立 formatter／analyzer 與 CI 尚未定案。

下一個建議 Task：階段 2「任務設定與掃描」；若上述語意尚無法確認，可先執行同樣只依賴階段 1 的階段 4 離線 RC 介面與能力探測骨架，但真實 Drive 驗證仍需核准環境。

## 2026-12-06 — 階段 2：任務設定與掃描

- 實作多任務 YAML、唯一任務 ID、目錄重疊檢查與唯讀 CLI 掃描，新增 [範例](../examples/scan.yaml)。
- `dotnet build` 通過，0 warnings、0 errors。`dotnet test` 通過，8 項測試包含多任務、同名照片、等待邊界、排除優先、來源內容與修改時間保持不變，以及無效設定。
- Windows CLI 實測只輸出來源內合格照片，略過指向外部目錄的 junction。將該 junction 設為來源根目錄時，CLI 拒絕並以 2 結束。
- 尚未驗證實際 Drive 路徑別名與 Hash。建議階段 4 使用隔離 Drive 驗證 remote 別名、改名可見性和可比較 Hash。掃描期間若來源可被其他程序任意替換，仍有檢查與使用之間的競態，建議限制來源目錄寫入權限，並在後續傳輸前後重查路徑及檔案中繼資料。
- 下一個建議 Task 為階段 3「本機狀態與單機互斥」。沿用不分大小寫的任務 ID 語意，依 ADR 0001 用 SQLite 驗證重啟後的狀態與唯一鍵，並用雙程序測試驗證共用鎖。
