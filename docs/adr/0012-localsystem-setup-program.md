# ADR 0012：設定程式與 LocalSystem 部署

## 背景與選項

FR-12 指定 WinForms 設定程式，FR-13 指定兩項服務以 LocalSystem 執行並自啟。可讓介面全程提權，也可將 Google 授權與需要系統權限的套用階段分開。預檢可增加服務宿主模式，或透過 Windows 排程工作以目標身分執行既有 CLI。

## 決策與影響

WinForms 使用登入者身分完成 rclone 授權或匯入，套用時提權呼叫 PowerShell。部署腳本沿用既有 SCM 註冊與 WinSW，以一次性 SYSTEM 排程工作執行狀態及角色預檢。通過後啟動兩項服務並設為開機自啟。ProgramData 保存受 ACL 保護的實際配置及本機狀態。

本決策更新 ADR 0011 中由設定程式新配置的服務帳號。手動部署仍可使用明確指定的服務認證。設定程式遇到已註冊服務時停止套用，原地移轉需另行規劃。依賴 Windows Task Scheduler，實際 OAuth 與未登入的重開機仍須隔離 VM 驗收。
