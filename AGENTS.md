# AGENTS.md

## Agent 工作方式

本文件是提供給 Codex 與其他程式代理的 repository 層級指示。若使用者或更高層級指示與本文件衝突，遵循較高優先級指示。

### 開始工作前
- 先閱讀 `README.md`、`CLAUDE.md`、`docs/CODE_REVIEW.md`、`SECURITY.md`、`docs/project-structure.md`、`video-editor-spec.md` 及受影響模組。
- 本專案是 Windows WPF 影片編輯器；Core 放純規則與 FFmpeg 呼叫，App 負責 WPF／LibVLC UI。遵守既有依賴方向與 ArchitectureTests。
- 修改前檢查 Git 狀態、規格決策、完整呼叫流程與測試；不覆蓋使用者未提交的變更。
- 規格未定義時先提出問題，不自行變更產品行為或時間軸語意。

### 實作原則
- 影格運算使用既有 FrameMath 等型別；維持入點包含、出點不包含與同軌不重疊等時間軸不變量。
- 分清來源時間、時間軸時間、影格率、VFR／CFR 與音訊時間，不用浮點近似取代既有精度規則。
- FFmpeg 參數安全傳遞，避免 shell 字串拼接；ProcessRunner 必須處理取消、逾時、行程樹、stdout／stderr 與暫存檔清理。
- 遵守 WPF Dispatcher 與 LibVLC callback 執行緒界線；妥善釋放播放器、Bitmap、Stream、快取及背景工作。
- 預覽與匯出在裁切、旋轉、鏡像、倒放、空白及音訊等行為須與規格一致。

### Code Review 與驗證
- 審查完整 PR Diff 與 Core／App 上下游，先讀 `docs/CODE_REVIEW.md`。
- Critical／High findings 是合併阻擋項，修正後重新驗證。
- 建議驗證：
  ```bash
  dotnet build VideoEditor.slnx --configuration Release
  dotnet test
  dotnet test --filter "Category!=Integration"
  ```
- 完整整合測試需要 FFmpeg／ffprobe（含 libx264、libx265）；WPF／LibVLC UI 與 Windows 發行資料夾需在 Windows 實機驗證。
- 不得將未執行的整合測試或實機驗收標示為通過。

### 提交規則
- PR 使用 `.github/PULL_REQUEST_TEMPLATE.md`。
- 每次 commit 前執行可用的 `/code-review`；若環境沒有此指令，明確說明並手動依 `docs/CODE_REVIEW.md` 審查。
- 不提交影片素材、使用者媒體、憑證或本機建置產物。
