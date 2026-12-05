# FactoryFileRelay

透過 Google Drive 暫存區在廠區間搬運檔案。工具驗證傳輸結果，確認檔案在目的端落地後清理中繼檔，並支援中斷後恢復。

目前已完成 .NET 10 walking skeleton；傳輸功能尚待實作。已指定 C#、.NET 10 與 rclone RC API，並要求支援服務及 CLI 模式。

## 快速入門

需求：.NET SDK 10.0.303 或相容的 10.0 修補版本。

```powershell
dotnet build
dotnet test
dotnet run --project src/FactoryFileRelay
```

- [專案需求與驗收](docs/requirements.md)
- [傳輸任務需求](docs/components/transfer/requirements.md)
- [執行與維運需求](docs/components/operations/requirements.md)
- [公開專案資訊與 OAuth 準備需求](docs/components/oauth-public-info/requirements.md)
- [實作進度](docs/progress.md)
