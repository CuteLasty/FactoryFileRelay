# ADR 0011：Windows 安裝包內附 rclone

設定程式建立的新服務身分與啟用流程見 [ADR 0012](0012-localsystem-setup-program.md)。

## 背景與選項

ZIP 部署要求操作者另外取得並運行 rclone RC。可繼續由部署端管理 RC、開發專用服務宿主，或由安裝包交付 rclone 與通用 SCM 宿主。

## 決策與影響

Inno Setup 交付 Windows x64 自包含主程式、經雜湊驗證的 rclone 與 WinSW。主程式沿用 ADR 0010 的原生服務入口，WinSW 負責 rclone 程序生命週期。兩服務採同一個專用帳號，主服務在 SCM 相依於 rclone，主機維持單角色。

安裝程式與服務啟用分兩步。操作者用互動 PowerShell 配置帳號與憑證，再以服務帳號預檢本機與遠端存取。RC 僅監聽 IPv4 loopback 並要求驗證。服務環境使用受保護的 Registry 值，OAuth 設定與 SQLite 狀態放在程式目錄之外。升級需安排停機及重新預檢，解除安裝依保留政策保留資料。
