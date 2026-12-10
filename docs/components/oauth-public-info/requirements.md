# Component Level Requirements — 公開資訊與 OAuth 準備

## 已確認

- 為 Google OAuth 註冊準備，在儲存庫的 [site/](../../../site/) 維護 FactoryFileRelay 的公開首頁及隱私權政策。發布平台選用 GitHub Pages，正式網域待確認。

## 第一次部署 GitHub Pages

1. **推送提交。** 在專案資料夾的 PowerShell 執行：

   ```powershell
   git push origin main
   ```

2. **啟用 GitHub Pages。** 開啟 [FactoryFileRelay 的 Pages 設定](https://github.com/CuteLasty/FactoryFileRelay/settings/pages)。在 **Build and deployment → Source** 選 **GitHub Actions**。專案已包含部署工作流程，可以略過 GitHub 顯示的範本。[GitHub Pages 官方說明](https://docs.github.com/en/pages/getting-started-with-github-pages/configuring-a-publishing-source-for-your-github-pages-site#publishing-with-a-custom-github-actions-workflow)
3. **執行第一次部署。** 開啟 [Actions](https://github.com/CuteLasty/FactoryFileRelay/actions)，在左側選 **Deploy public site to GitHub Pages**。點 **Run workflow**，選 `main` 分支，再點綠色的 **Run workflow**。等該次執行顯示綠色勾勾。
4. **確認網站可公開存取。** 回到 **Settings → Pages**，點 **Visit site**。用無痕視窗開啟首頁，再點「隱私權政策」，確認兩頁都可透過 HTTPS 讀取。尚未設定自訂網域時，使用以下網址。

   - [FactoryFileRelay 首頁](https://cutelasty.github.io/FactoryFileRelay/)
   - [隱私權政策](https://cutelasty.github.io/FactoryFileRelay/privacy.html)

之後推送至 `main` 的 `site/` 變更會自動部署。工作流程只上傳 `site/`。

## Google OAuth 設定

1. 正式送審前，為 GitHub Pages 綁定你擁有的自訂網域，並透過 Google Search Console 驗證網域擁有權。再次用無痕視窗確認新網址上的首頁與隱私權政策都可透過 HTTPS 讀取。[GitHub 自訂網域設定](https://docs.github.com/en/pages/configuring-a-custom-domain-for-your-github-pages-site/managing-a-custom-domain-for-your-github-pages-site)
2. 在 **Google Auth Platform → Branding** 設定應用程式名稱、支援信箱、正式網域上的首頁與隱私權政策網址，以及已授權網域。對照實際部署確認資料處理與聯絡方式，再依受眾及 Drive 權限確認是否送審。

- [Google OAuth 正式上線要求](https://developers.google.com/identity/protocols/oauth2/production-readiness/policy-compliance)

## 建議與驗收

- 公開內容應解釋專案用途、Google Drive 在檔案中繼流程中的角色，以及適用的資料使用資訊。發布前檢查公開內容與實際產品行為相符，並確認頁面可公開存取且未包含私密環境資訊。
- 由工程在準備註冊時依帳號類型、受眾及實際申請權限核對當時適用的官方要求。目錄與內容準備、公開發布、OAuth 註冊或審核各自驗收。

## 待確認

- 註冊與公開資訊的責任人、正式網域、支援信箱，以及應用程式是否僅供組織內部使用。網頁目前以專案 Issues 作為聯絡入口，正式發布前由負責人確認或替換。
