# Component Level Requirements — 公開資訊與 OAuth 準備

## 已確認

- 為 Google OAuth 註冊準備，在儲存庫的 [site/](../../../site/) 維護 FactoryFileRelay 的公開首頁及隱私權政策。發布平台選用 GitHub Pages，正式網域待確認。

## 發布與 OAuth 設定

1. 在 GitHub 儲存庫開啟 **Settings → Pages**，將 **Source** 設為 **GitHub Actions**。網站變更合併到 `main` 時會觸發部署，也可在 **Actions** 中從 `main` 手動執行 **Deploy public site to GitHub Pages**。工作流程只上傳 `site/`。若未設定自訂網域，預設站址為 `https://cutelasty.github.io/FactoryFileRelay/`。
2. 正式 OAuth 用途請依 Google 的網域擁有權要求，為 GitHub Pages 綁定自有網域，並透過 Google Search Console 驗證該網域。發布後確認首頁與 `privacy.html` 都可匿名透過 HTTPS 存取。
3. 在 **Google Auth Platform → Branding** 設定應用程式名稱、支援信箱、首頁網址、隱私權政策網址與已授權網域。對照實際部署確認資料處理與聯絡方式，再依受眾及 Drive 權限確認是否送審。

- [GitHub Pages 發布來源](https://docs.github.com/en/pages/getting-started-with-github-pages/configuring-a-publishing-source-for-your-github-pages-site)
- [Google OAuth 正式上線要求](https://developers.google.com/identity/protocols/oauth2/production-readiness/policy-compliance)

## 建議與驗收

- 公開內容應解釋專案用途、Google Drive 在檔案中繼流程中的角色，以及適用的資料使用資訊。發布前檢查公開內容與實際產品行為相符，並確認頁面可公開存取且未包含私密環境資訊。
- 由工程在準備註冊時依帳號類型、受眾及實際申請權限核對當時適用的官方要求。目錄與內容準備、公開發布、OAuth 註冊或審核各自驗收。

## 待確認

- 註冊與公開資訊的責任人、正式網域、支援信箱，以及應用程式是否僅供組織內部使用。網頁目前以專案 Issues 作為聯絡入口，正式發布前由負責人確認或替換。
