# ADR 0010：Windows Service 宿主

## 背景與選項

FR-01 要求同一角色在 CLI 與 Service 下沿用相同流程。可以用外部程序包裝前景與 EOF 入口，也可以用 .NET 提供的 SCM 生命週期直接接入取消訊號。直接接入可由同一應用程式回報執行失敗與處理停止。

## 決策與影響

- Windows Service 入口使用與現有 .NET 10 套件相同版本分支的 `Microsoft.Extensions.Hosting.WindowsServices`，由 Generic Host 接收 SCM 停止訊號。
- 宿主執行既有的上傳或接收週期。受管理的專用執行緒持有狀態工作階段，讓 Mutex 在同一執行緒取得與釋放。Service 停止時取消目前操作並等待工作退出，Generic Host 的停止等待上限為兩分鐘。意圖已持久化的工作可於重啟對帳。
- Service 命令接受絕對設定檔及狀態目錄路徑。現有 CLI 維持 Ctrl+C 及 EOF 控制。部署前另以目標帳號檢查 SCM、日誌目錄、RC、Drive 憑證及跨執行方式的互斥。
