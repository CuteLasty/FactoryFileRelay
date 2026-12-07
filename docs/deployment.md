# FactoryFileRelay Windows 安裝

安裝包包含 Windows x64 自包含程式、PowerShell 安裝及解除安裝指令和 YAML 範本。每台主機選擇上傳或接收角色，因為兩種角色共用同一把主機工作鎖。

## 部署前準備

- Windows x64 主機及具 SCM 註冊權限的管理員。準備專用 Windows 服務帳號及其「以服務方式登入」權限。讓 rclone RC 與 FactoryFileRelay 使用相同 Windows 帳號，並確認該帳號可存取安裝檔、來源或接收目錄與本機狀態目錄。
- 為各任務準備互不重疊的 Google Drive 中繼路徑及有相應權限的 rclone profile。由該服務帳號啟動具驗證的本機 rclone RC，建議端點為 `http://127.0.0.1:5572/`。主機重啟後須能重新啟動 rclone RC。安裝包由使用者提供 rclone 及其設定。
- 將 YAML 從 `examples` 複製到預定的設定位置，填寫任務 ID、Drive 路徑、本機目錄及週期。YAML 內相對路徑以設定檔所在目錄為基準。先建立所需目錄。接收端由 YAML 指定狀態目錄，上傳端安裝時以參數指定。
- 啟用 `cleanupAfterReceive` 時另準備受保護的短效 Drive token 檔，以及會定期原子替換它的供應程序。接收帳號須可讀，供應帳號須可建立及替換。可先以關閉自動清理的 YAML 完成基本交付驗收。

## 註冊服務

解壓縮後，以系統管理員 PowerShell 從套件目錄執行。服務註冊為手動啟動；請選擇尚未使用的服務名稱與安裝目錄。

```powershell
$serviceCredential = Get-Credential -Message '輸入 Windows 服務帳號'
$rcCredential = Get-Credential -Message '輸入本機 rclone RC 帳密'
.Install-FactoryFileRelay.ps1 -Role Receive -Configuration 'C:\Relay\config\receive.yaml' `
    -ServiceCredential $serviceCredential -RcCredential $rcCredential
```

上傳主機改用 `-Role Upload -Configuration 'C:\Relay\config\scan.yaml' -UploadStateDirectory 'C:\Relay\upload-state'`。安裝程式將 RC 帳密寫入該服務的 Windows Registry 環境設定，請依主機憑證管理規範限制管理員存取。若接收 YAML 啟用自動清理，請加上 `-CleanupTokenFile 'C:\Relay\secrets\drive-token'`。

## 初始化及驗收

先讓 rclone RC 就緒。以預定服務帳號執行命令，並在該執行視窗提供 `FFR_RC_USER` 與 `FFR_RC_PASSWORD`。接收端使用 YAML 所指定的狀態目錄。

```powershell
$exe = Join-Path $env:ProgramFiles 'FactoryFileRelay\FactoryFileRelay.exe'
& $exe state-check 'C:\Relay\receive-state'
& $exe service-check receive 'C:\Relay\config\receive.yaml'
```

上傳端執行 `state-check <upload-state-directory>` 及 `service-check upload <loopback-url> <scan.yaml> <upload-state-directory>`。測試自動清理時，在預檢程序設定 `FFR_DRIVE_ACCESS_TOKEN_FILE`，接收預檢加上 `--cleanup`。供應帳號以 `service-check credential-provider <absolute-token-file>` 預檢。

預檢通過後，由管理員執行 `Start-Service FactoryFileRelay`。用合成檔驗證交付及 SHA-256，再執行 `Stop-Service FactoryFileRelay`、`state-check` 和再次啟動，確認工作鎖釋放且重啟無重複交付。確認 rclone RC 的啟動順序與故障恢復後，再設定部署所需的服務啟動方式。

## 解除安裝

在管理員 PowerShell 執行 `.Uninstall-FactoryFileRelay.ps1 -ServiceName FactoryFileRelay`，停止並移除該服務。安裝檔、設定、SQLite 狀態和傳輸資料由營運人員按保留政策處理。
