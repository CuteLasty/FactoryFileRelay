# FactoryFileRelay

透過 Google Drive 暫存區在廠區間搬運檔案。工具驗證傳輸結果，確認檔案在目的端落地後清理中繼檔，並支援中斷後恢復。

目前可離線載入多任務 YAML、掃描來源照片及檢查本機 SQLite 狀態。傳輸功能尚待實作。

## 快速入門

需求：.NET SDK 10.0.303 或相容的 10.0 修補版本。

```powershell
dotnet build
dotnet test
dotnet run --project src/FactoryFileRelay
```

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

- [專案需求與驗收](docs/requirements.md)
- [傳輸任務需求](docs/components/transfer/requirements.md)
- [執行與維運需求](docs/components/operations/requirements.md)
- [公開專案資訊與 OAuth 準備需求](docs/components/oauth-public-info/requirements.md)
- [實作進度](docs/progress.md)
