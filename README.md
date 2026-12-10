# FactoryFileRelay

公開網站的原始碼位於 [site/](site/)，包含應用程式首頁與隱私權政策。GitHub Pages 與 Google OAuth 的設定步驟見 [公開資訊發布說明](docs/components/oauth-public-info/requirements.md)。

透過 Google Drive 暫存區在廠區間搬運檔案。工具驗證傳輸結果，確認檔案在目的端落地後清理中繼檔，並支援中斷後恢復。

目前可載入多任務 YAML、掃描來源照片，並透過 rclone RC 執行單輪上傳、發布和下載。可選擇在發布後刪除來源，實際中繼刪除仍待接入。

## 快速入門

Windows x64 的服務安裝包與部署前準備見 [Windows 安裝](docs/deployment.md)。
從原始碼建立安裝包可執行 `./installer/New-FactoryFileRelayPackage.ps1 -OutputDirectory ./bin/installer`。

需求：.NET SDK 10.0.303 或相容的 10.0 修補版本。

```powershell
dotnet build
dotnet test
dotnet run --project src/FactoryFileRelay
```

隔離 Drive 的雙角色端到端案例為 `ParallelUploadAndReceiveKeepMatchingNamesIsolatedAndCleanAcrossReruns`。執行環境須提供既有的隔離 RC 設定（`FFR_DRIVE_TEST_ROOT`、`FFR_DRIVE_TEST_RC_URL`、`FFR_RC_USER`、`FFR_RC_PASSWORD`）和清理憑證來源。案例會在隔離根目錄建立專屬合成資料目錄，跑兩個同名檔的上傳、接收及清理，最後移除該案例建立的資料。

若要量測接近現場單檔大小的合成負載，另設 `FFR_DRIVE_TEST_LOAD=1` 並執行 `ParallelRelayMeasuresMultiFileImageSizeWorkload`。案例為兩個任務、各 3 個 5 MiB 合成檔，分別量測發布、接收及清理耗時，並核對 SHA-256 與重跑結果。

`ParallelUploadWatchPublishesNewlyEligibleFilesOnTheNextRound` 使用相同設定，在同一個上傳前景程序驗證兩輪發布。第二輪測試檔在第一輪後才達到掃描門檻，案例記錄從符合資格到發布摘要的時間，並驗證接收端處理兩輪累積的批次。

`ParallelRelayMeasuresScheduledBacklog` 使用相同隔離設定及 `FFR_DRIVE_TEST_LOAD=1`。兩個任務各分兩輪發布 12 個 5 MiB 檔案，共 120 MiB。第二輪檔案經過實際一分鐘掃描等待，上傳每輪間隔 65 秒。測試量測發布等待、積壓檔數與位元組、接收和清理耗時，並核對批次成員、SHA-256 及重跑結果。

增加至 100 檔時，另設 `FFR_DRIVE_TEST_100_FILES=1` 並只篩選 `ParallelRelayMeasuresHundredFileBacklog`。兩個任務各分兩輪發布 50 個 5 MiB 檔案，共 500 MiB。需預留至少 1,000 MiB 本機空間供來源及接收檔案，並提供涵蓋執行期間的清理憑證。案例記錄每輪累積積壓及各任務清理耗時。

`CleanupResumesAfterReplacingRejectedCredentialFile` 使用相同隔離 RC 與清理憑證設定。測試先以無效憑證觸發 Drive 拒絕，確認資料及完成檔保留，再原子替換測試專用的憑證檔，以同一個清理流程接續。測試結束會移除測試專用憑證檔。

較窄的 `InterruptedRcWriteUsesSavedIntentAcrossRestart` 案例只需隔離 RC 設定。它取消上傳端的 RC 呼叫、重開狀態，再確認真正的 Drive 寫入已完成時能對帳，未送出的寫入結果不明時會保留待處理。

`StoppingDedicatedRcloneDuringUploadLeavesUnconfirmedBatchForReadOnlyRecovery` 需要隔離 Drive 根目錄及 `FFR_DRIVE_TEST_RCLONE_EXE`（rclone 的絕對路徑）。測試自行啟動專用 loopback RC，確認傳輸已有部分進度後，只停止並重啟該測試程序，再核對原批次與清理測試資料。

下載方向可用 `StoppingDedicatedRcloneDuringDownloadPreservesUnverifiedStaging`，使用相同環境。它以已發布的合成檔啟動下載，在部分傳輸時停止專用 RC，再確認重啟後沒有正式落地、重送下載或排入中繼清理。

### Windows Service 入口

SCM 的執行命令使用 `windows-service <service-name> <watch-command> ...`，服務名稱須與 SCM 設定一致。支援 `download-watch`、`upload-watch` 與 `upload-watch-all`，沿用前景命令的參數，設定檔及命令列指定的狀態目錄須用絕對路徑。

```powershell
& 'C:\Relay\FactoryFileRelay.exe' windows-service RelayReceive download-watch 'C:\Relay\config\receive.yaml'
```

服務帳號沿用既有 RC 與 Drive 憑證設定。使用 YAML 的 `rollingLog` 可保留無主控台環境下的傳輸摘要。實際 SCM 註冊及服務帳號驗收由部署環境處理。

### Service 帳號預檢

以預定的服務帳號執行以下命令，沿用既有的 `FFR_RC_USER` 與 `FFR_RC_PASSWORD`。預檢需要已初始化的狀態目錄，並取得與前景程序相同的工作鎖。

```powershell
dotnet run --project src/FactoryFileRelay -- service-check receive path/to/receive.yaml
dotnet run --project src/FactoryFileRelay -- service-check upload http://127.0.0.1:5572/ path/to/scan.yaml path/to/state
```

預檢測試本機必要目錄與既有日誌檔的存取，以及各任務的 Drive 目錄列舉。上傳僅在設定來源清理的任務測試來源目錄寫入。寫入探測使用關閉時即移除的暫存檔。結束碼 `0` 表示通過，`2` 表示無法啟動預檢，`3` 表示工作鎖占用，`4` 表示至少一項檢查失敗。Drive 寫入與 Service 啟停需另行驗收。

上傳批次卡住時，可在停止工作程序後，查指定任務的既有 SQLite 狀態：

```powershell
dotnet run --project src/FactoryFileRelay -- upload-status path/to/scan.yaml path/to/state product-a
```

摘要提供批次 ID、階段及已驗證、未確認、未開始的成員數。若顯示 `PublicationUnconfirmed`，應先對帳再決定後續操作；`ScopeChanged` 表示目前設定與保存的批次範圍不同。此命令使用唯讀 SQLite 並共用工作鎖，沒有 RC 呼叫。

可在隔離環境以 `upload-stage-once` 暫存上傳。沿用 RC 驗證環境變數，來源目錄與既有狀態目錄須互不包含。

```powershell
dotnet run --project src/FactoryFileRelay -- upload-stage-once http://127.0.0.1:5572/ path/to/scan.yaml path/to/state product-a
```

此命令會規劃或沿用原批次，回報逐檔驗證後的批次狀態。批次維持原名，來源保留。結束碼 `0` 為已驗證或無候選，`2` 為設定或執行錯誤，`3` 為鎖已占用，`4` 為有批次未驗證或須發布對帳。

要在同一輪完成發布，可用 `upload-once`。它會在所有成員驗證通過後，於原批次目錄根目錄寫入 `done.txt`。此檔是包含批次 ID、相對路徑、大小及 SHA-256 的 JSON 清單。接收端驗證清單與遠端成員一致後才下載資料檔。

要使用新版協定，請在配對的上傳與接收 YAML 任務各設 `baseFolderManifest: true`。新版在產品 Drive 資料夾第一層發布 `<timestamp>.txt`，接收端據此尋找同名批次目錄。若要啟用自動清理或執行 `download-cleanup`，接收任務另須設定 `baseFolderId` 為產品 Drive 資料夾的物件 ID。切換前請先完成原協定待處理的批次，再為配對任務切換協定。

```powershell
dotnet run --project src/FactoryFileRelay -- upload-once http://127.0.0.1:5572/ path/to/scan.yaml path/to/state product-a
```

來源預設保留。要啟用刪除，在指定任務設定 `deleteSourceAfterPublish: true`。此設定也適用同一來源和 Drive 範圍內，已確認發布但尚未清理的歷史批次。清理會保留已變動的來源，並可在下次 `upload-once` 接續。避免其他程式寫入來源子目錄中的 `.factoryfilerelay-cleanup`。回傳碼 `4` 時，查看輸出的 `sourceCleanup`，以辨識待查或暫時無法清理的成員。

要在前景週期執行指定上傳任務，可用 `upload-watch`。第一輪立即執行，後續每輪完成後等待指定秒數（1 至 86400），逐輪輸出與 `upload-once` 相同的 JSON 摘要。互動執行按 Ctrl+C 停止；由程序監督時可在重導標準輸入後使用 `--stop-on-eof`。

```powershell
dotnet run --project src/FactoryFileRelay -- upload-watch http://127.0.0.1:5572/ path/to/scan.yaml path/to/state product-a 60
```

要週期執行 YAML 中的全部上傳任務，可用 `upload-watch-all`，最後兩個數字分別是等待秒數與同時執行的任務上限（1 至 32）。每輪結束後按設定順序輸出任務摘要。請為各任務配置獨立的來源與 Drive 中繼目錄，避免不同 remote 別名或捷徑指向重疊的 Drive 範圍。

```powershell
dotnet run --project src/FactoryFileRelay -- upload-watch-all http://127.0.0.1:5572/ path/to/scan.yaml path/to/state 60 2
```

在上傳 YAML 頂層加入 `rollingLog`（例如 `maxBytes: 1048576`、`retainedFiles: 5`），即可讓 `upload-once`、`upload-watch` 及 `upload-watch-all` 在狀態目錄寫入 `upload.log.jsonl`。輪替檔數包含目前檔案。日誌記錄每輪已確認的發布檔數與位元組、耗時、清理數與失敗類別，省略檔名及遠端路徑。省略此設定時維持既有 CLI 摘要輸出。

將 [範例設定](examples/scan.yaml) 複製至你的設定目錄，調整各任務的來源與 Drive 目錄，再從儲存庫根目錄執行：

```powershell
dotnet run --project src/FactoryFileRelay -- scan path/to/scan.yaml
```

`sourceRoot` 可用絕對路徑或相對於 YAML 所在目錄的路徑。掃描只執行一次，每行輸出一筆包含 `taskId` 和 `relativePath` 的 JSON。掃描失敗時結束碼為 2。候選清單包含檔名，請依現場資料政策保管。

以既有的受控本機目錄檢查狀態存取與互斥：

```powershell
dotnet run --project src/FactoryFileRelay -- state-check path/to/state
```

首次執行會建立 `relay.sqlite`。結束碼 0 表示狀態可用，2 表示狀態無法使用，3 表示另一個工作程序持有鎖。加上 `--hold` 可持鎖至讀到一行輸入或 EOF，供另一個程序驗證互斥。

在已核准的隔離環境，透過執行環境提供 `FFR_RC_USER` 與 `FFR_RC_PASSWORD`，再對綁定 loopback 且已開啟驗證的 rclone 執行唯讀探測：

```powershell
dotnet run --project src/FactoryFileRelay -- rc-probe http://127.0.0.1:5572/ drive:relay-test
```

成功時輸出後端宣告的 `DirMove` 與 `Hashes`。失敗時結束碼為 2。能力旗標仍需以實際目錄與測試檔確認。

隔離 Drive 驗收須手動啟用。將 `FFR_DRIVE_TEST_ROOT` 指向核准的測試目錄，`FFR_DRIVE_TEST_RC_URL` 指向已驗證的 loopback RC，並提供相同的 RC 驗證環境變數。測試會建立、改名及清理一次性合成批次：

```powershell
dotnet test --filter FullyQualifiedName~DrivePublicationTests
```

只驗證真實 RC 下載到本機，可使用 `dotnet test --filter FullyQualifiedName~VerifiedDownloadLandsInTheBoundLocalDirectory`。此案例會在隔離目錄建立一次性合成批次，並於驗收後清理。

提供相同的 RC 驗證環境變數後，可執行單輪下載：

```powershell
dotnet run --project src/FactoryFileRelay -- download-once http://127.0.0.1:5572/ drive:relay-test receive-a path/to/incoming path/to/state rename
```

目的地與狀態目錄須預先建立且互不包含。保留同一個任務 ID 與狀態目錄以供後續執行。最後一個參數可為 `rename`（預設）、`skip` 或 `overwrite`。命令輸出 JSON 計數與失敗分類，並回報待清理數量。結束碼為 `0`（輪次完成）、`2`（設定或執行無法繼續）、`3`（工作鎖已持有）或 `4`（發現失敗或有檔案未完成）。中繼刪除由後續流程負責。

多任務可使用 [接收設定範例](examples/receive.yaml)。設定內的相對路徑以 YAML 所在位置為準。各任務使用獨立的目的目錄與中繼資料夾，共用 RC 與狀態目錄。輸出每個任務一筆含 `taskId` 的 JSON 摘要。

摘要的 `delivered` 與 `skipped` 只計本輪新增結果。`previouslyFinalized` 計沿用的已交付或略過結果，`awaitingCleanup` 包含先前輪次仍待清理的項目。

```powershell
dotnet run --project src/FactoryFileRelay -- download-once path/to/receive.yaml
```

接收端也可在前景持續執行。第一輪立即開始，每輪結束後等待 YAML 的 `pollSeconds`（預設 60 秒），再開始下一輪。按 Ctrl+C 停止。

接收摘要的 `batchesReadyForCleanup` 表示本輪確認所有資料檔已有清理結果、且原 `done.txt` 仍可核對的批次數。此計數會在每輪重新驗證。

下載中斷後，可用 `download-status` 查詢指定接收任務的未完成落地紀錄。命令取得共用工作鎖後，以唯讀方式查詢既有 SQLite，無須 RC 憑證。預設隱藏路徑。加上 `--show-paths` 才會顯示通過範圍及意圖檢查的成員相對路徑。工作鎖被占用時回傳 `3`，設定或狀態無法讀取時回傳 `2`。

```powershell
dotnet run --project src/FactoryFileRelay -- download-status path/to/receive.yaml product-a --show-paths
```

JSON 的 `members` 列出 `batchId`、`phase` 與 `canRequestRetry`。後者為真表示保存的紀錄允許請求單檔重試，實際重試仍須重新查核遠端物件及完整性。遇到 `RenamePending` 或 `ReplacementPending`，可由接收流程對帳。遇到 `ScopeChanged`，先核對原任務範圍。遇到 `NeedsReview`，先查接收日誌與狀態紀錄。

以批次 ID 與相對路徑指定單檔重試。命令須取得接收工作鎖，並重查同一物件及其完整性。原暫存缺失或驗證失敗時，才以新暫存名稱重新下載。重試保留舊暫存，成功交付後可用既有清理流程處理中繼檔。

```powershell
dotnet run --project src/FactoryFileRelay -- download-retry path/to/receive.yaml product-a 20261206120000 nested/photo.jpg
```

要清理已落地或按規則 Skip 的新版批次資料檔，使用 `download-cleanup`。此命令將資料檔移入 Drive 資源回收筒，保留 `done.txt`。沿用 RC 驗證環境變數，另由執行環境提供有效的 `FFR_DRIVE_ACCESS_TOKEN`。發布後須限制其他程序移動批次與祖先目錄。摘要回報已完成、待查及略過的舊批次成員數，有待查成員時回傳 `4`。

```powershell
dotnet run --project src/FactoryFileRelay -- download-cleanup path/to/receive.yaml product-a
```

加上 `--finalize` 可在資料清理後，將符合收尾資格的 `done.txt` 移入資源回收筒。完成檔有獨立的 SQLite 意圖，寫入結果不明時可再次以 `--finalize` 進行唯讀對帳。摘要以 `finalizedBatches` 和 `finalizationNeedsReview` 回報結果。空批次資料夾會保留。

長期執行可用 `FFR_DRIVE_ACCESS_TOKEN_FILE` 指向受保護的絕對檔案路徑。由外部憑證管理程序取得短效 token，並原子替換只含一個 token 的檔案。每次 Drive 操作都會重新讀取；同一次條件清理的讀取與寫入使用相同 token。請只設定一種憑證來源。用 `service-check receive <receive.yaml> --cleanup` 可檢查目前帳號能否讀取且解析憑證來源；Drive 清理授權須另外驗收。

以憑證供應程序的帳號執行 `service-check credential-provider <absolute-token-file>`，可預檢憑證所在目錄的建立、同目錄替換及讀回能力。命令使用兩個暫用檔，完全無須提供憑證值，失敗回傳 `4` 並輸出失敗類型。現有憑證檔的專屬權限及實際換發仍須以供應程序驗收。

要在接收輪次內自動清理，在接收 YAML 頂層設定 `cleanupAfterReceive: true`（預設關閉）。YAML 版的 `download-once` 與 `download-watch` 會在同一把工作鎖下接收、清理已完成交付或 Skip 的新版資料檔，再收尾符合條件的批次。可先使用相同 YAML 執行 `service-check receive` 預檢憑證來源。接收摘要包含清理筆數、完成批次數與待查數。

接收 YAML 的 `maxParallel` 可限制同時執行的任務數（1 至 32，預設 1），適用於 YAML 版的 `download-once` 與 `download-watch`。並行時，摘要與輪替日誌會在整輪結束後按設定順序寫入。請確認各任務的 Drive 目錄實際獨立，包括 remote 別名及捷徑。

```powershell
dotnet run --project src/FactoryFileRelay -- download-watch path/to/receive.yaml
```

由其他程序監督時，可加上 `--stop-on-eof` 並重導標準輸入。監督程序保持輸入管線開啟，關閉管線即可要求正常停止。互動執行可繼續使用 Ctrl+C。

接收 YAML 可用 `discoveryMaxAttempts` 設定連續批次發現的最大嘗試次數（預設 `0` 表示維持無上限），並以 `discoveryRetrySeconds` 設定最短嘗試間隔（預設 60 秒）。啟用後，重啟會保留計數與最早重試時間。成功發現會自動重設。耗盡時回報 `RetryExhausted`。

設定 `rollingLog` 可把任務摘要另存到狀態目錄的 `receive.log.jsonl`。預設每檔最多 1 MiB，保留 5 檔（含目前檔），可用 `maxBytes` 與 `retainedFiles` 調整。使用固定檔名輪替，檔案日誌寫入失敗時命令會停止並回報錯誤。

排除故障並停止接收程序後，用原接收設定重設指定任務目前中繼範圍的唯讀預算。命令回報 `reset` 或 `unchanged`，並使用相同工作鎖與既有 SQLite。

```powershell
dotnet run --project src/FactoryFileRelay -- reset-discovery-retry path/to/receive.yaml receive-a
```

- [專案需求與驗收](docs/requirements.md)
- [傳輸任務需求](docs/components/transfer/requirements.md)
- [執行與維運需求](docs/components/operations/requirements.md)
- [公開專案資訊與 OAuth 準備需求](docs/components/oauth-public-info/requirements.md)
- [實作進度](docs/progress.md)
