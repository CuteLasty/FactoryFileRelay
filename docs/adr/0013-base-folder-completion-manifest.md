# ADR 0013：在產品 Base Folder 發布批次完成清單

## Status

已採納並實作。正式入口與原始碼皆採用同層清單。取代 [ADR 0006](0006-done-manifest-publication.md) 的發布位置與舊格式相容規則。

## Context

內部測試期間可直接切換協定。原先需進入各批次目錄查找完成清單。

## Decision drivers

讓下載端只列舉產品 Base Folder 第一層即可找出已發布批次，維持完整性及安全清理。

## Considered options

保留批次內的 `done.txt`、以 `_done` 目錄表示發布，或將完成清單移至批次目錄同層。

## Decision

- 照片及子目錄上傳到 `<timestamp>/`。整批大小與 SHA-256 驗證成功後，最後在同一 Base Folder 第一層上傳 `<timestamp>.txt`。內容沿用 UTF-8 JSON 的 `version`、`batchId` 與 `members`，成員包含 `path`、`size`、`sha256`。
- 下載端僅從第一層符合命名規則的清單發現批次，核對其檔名、批次 ID、同名目錄與成員。首次清單暫時讀不到或成員尚未齊全時留待下一輪。
- 清單和批次目錄分別保存物件身分。部分清理後依交付或 Skip 及已確認的逐檔清理紀錄續作。全批中繼資料確認清理後，才可清理同層清單。
- 取消 `<timestamp>/done.txt` 和 `<timestamp>_done/`，無須相容或遷移。

## Consequences

發現批次不必進入未發布目錄。已發布候選仍需列舉並驗證對應批次內容。

## Risks

清單與目錄可能不同時可見。重名或物件身分不一致時不得交付或清理。

## Validation method

測試首層發現、兩種舊格式被略過、清單先可見、重啟續作、部分清理與最後清單清理。確認清單清理限制於原 Base Folder 及原物件。

## Conditions for revisiting

若實際列舉行為使首層發現不可靠，或引入需支援的外部協定使用者，再評估。
