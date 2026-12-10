# FactoryFileRelay Windows 安裝

每台主機選擇上傳或接收角色，因為兩種角色共用同一把主機工作鎖。Inno Setup 安裝包內含 Windows x64 自包含主程式、rclone、WinSW 與 YAML 範本。原 ZIP 流程亦可使用，見下方部署說明。

## Inno Setup 建置與安裝

### 設定程式

若全新部署預檢失敗，設定程式會區分 RC 就緒、SQLite／日誌、YAML／角色、本機目錄、Drive 列舉及 SYSTEM 排程等問題。若 SYSTEM 預檢有執行，管理員可在最近建立的 `%ProgramData%\FactoryFileRelay-<部署識別>\preflight-diagnostics.json` 查閱檢查名稱、任務 ID 和失敗分類。檔案不包含憑證或資料路徑。

「開啟任務 YAML」可讀取與目前角色相符的 `scan.yaml` 或 `receive.yaml`。用任務清單切換、新增或刪除任務，並修改任務 ID、本機目錄及 Drive 目錄。「儲存任務 YAML」會驗證任務後儲存至固定的 `%LOCALAPPDATA%\FactoryFileRelay\drafts\scan.yaml` 或 `receive.yaml`，並顯示結果和完整路徑。保留既有任務的其他設定值。整份匯入仍可直接用於部署，且優先於畫面上的任務清單。儲存草稿不會更新執行中服務。全新部署套用時，會在受保護的部署目錄儲存和使用角色對應的檔名，套用完成或失敗會以對話框顯示。

授權或匯入 `rclone.conf` 後，確認 remote 名稱，再按 Drive 目錄旁的「選擇資料夾…」。逐層開啟既有子資料夾，按「使用此資料夾」回填相對路徑。取消會保留原輸入，也可以直接手動填寫。

從 Setup 完成頁或開始功能表開啟 **FactoryFileRelay Configuration**。每台主機選一個角色，輸入現有的本機目錄、rclone remote 名稱及 Drive 相對目錄。新連線按「連接 Google Drive」，輸入已啟用 Drive API 的 Google OAuth Desktop app Client ID 和 Client Secret，再在 rclone 視窗及系統瀏覽器完成指定帳號授權。上傳授權使用 `drive`，基本下載使用 `drive.readonly`。也可匯入已授權的 `rclone.conf`，匯入會沿用該設定的授權。

設定程式要求新連線取得 refresh token，才會接受候選設定。Google OAuth 專案若採 External + Testing，含 Drive scopes 的 refresh token 有效期為七天。無人值守部署應依站點的 Google OAuth 政策準備可持續續期的授權。

可匯入既有多任務 YAML，任務的相對路徑以原 YAML 所在目錄解析。新部署使用獨立本機狀態，接收 RC 固定為套件的 loopback 端點。接收模式的中繼自動清理及其短效憑證沿用手動部署流程，基本設定程式建立的接收任務以清理關閉開始。

按「套用並啟動服務」後確認 UAC。套用在受保護的 `%ProgramData%\FactoryFileRelay-<部署識別>` 保存配置與狀態，先啟動 rclone，再透過一次性 SYSTEM 排程工作完成預檢，通過後啟動 FactoryFileRelay 並設定兩者開機自啟。兩台主機選定同一個實體 Drive 中繼資料夾，以合成檔驗證交付。

設定程式適用於全新註冊。偵測到既有服務時會停止，避免覆寫；既有服務仍按下列維護流程處理。

### 建置與手動部署

1. 在建置機準備 .NET SDK、符合使用授權的 Inno Setup 6.3 以上 `ISCC.exe`、官方 rclone Windows amd64 ZIP、WinSW x64 自包含執行檔及兩者對應的授權文件。建置時填入發行審核所核准的 SHA-256。同一發行版應重用同一組輸入，產物內的 `dependencies.json` 記錄版本目錄及雜湊。
2. 執行以下建置命令，使用產出的安裝程式與 SHA-256 在隔離 Windows VM 驗收。

```powershell
.\installer\New-FactoryFileRelaySetup.ps1 -Version 1.0.0 -OutputDirectory .\artifacts `
    -RcloneArchive $rcloneZip -RcloneSha256 $approvedRcloneHash -RcloneLicense $rcloneLicense `
    -WinSwExecutable $winSwExe -WinSwSha256 $approvedWinSwHash -WinSwLicense $winSwLicense `
    -Compiler $iscc
```

3. 執行 Setup。程式放在 Program Files。另在受 ACL 保護的 ProgramData 子目錄或現場指定位置準備 YAML、rclone 設定、狀態、日誌和選用的清理憑證。服務帳號需能讀取配置及操作指定資料目錄，使用 OAuth 的 rclone 帳號也需能更新其設定所在目錄。避免將密碼或 token 貼入命令列、安裝日誌或診斷輸出。
4. 從安裝目錄開啟提升權限的 PowerShell，依下方「註冊服務」取得兩組 `PSCredential`，使用相同角色參數並加上 `-InstallDirectory $PWD.Path -BundledRcloneConfig <絕對路徑>`。接收 YAML 的 RC 端點應為 `http://127.0.0.1:5572/`。兩個服務都會先註冊為手動啟動，rclone RC 帳密與主程式帳密分別由服務層級的 Registry 環境值提供，該位置需維持受保護。
5. 啟動 `FactoryFileRelayRclone`。在預定服務帳號下執行下方的狀態與角色預檢，再啟動 `FactoryFileRelay`。SCM 相依性提供啟動順序，RC 就緒仍由角色預檢確認。完成驗收後可依現場政策設定服務自動啟動及 SCM 復原。

### 升級與移除

- Setup 同版重裝及升級前會依序停止主程式和 rclone，保留服務註冊及安裝目錄以外的設定和狀態。維護時段內完成安裝後，先啟動 rclone，再重跑角色預檢並啟動主服務。首次從舊 ZIP 遷移時，先用舊版移除腳本移除舊服務，並將實際資料移出程式安裝目錄。
- 從 Windows 已安裝的應用程式執行解除安裝，會停止並刪除屬於該安裝的服務，再移除 Setup 安裝的檔案。配置與傳輸資料應保存在安裝目錄之外，按營運保留政策管理。

以下步驟原為 ZIP 部署撰寫。Inno Setup 使用者可沿用帳號準備及預檢步驟，並使用上述的註冊參數和服務移除流程。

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
