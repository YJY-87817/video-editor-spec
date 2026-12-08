# CLAUDE.md

## 專案工作規則

- 先讀 `README.md`、`docs/project-structure.md`、`video-editor-spec.md` 及受影響模組文件，再查看實際程式碼。
- 維持架構：`VideoEditor.Core` 放純規則與 FFmpeg 呼叫，`VideoEditor.App` 放 WPF／LibVLC UI；遵守依賴方向並保留 `ArchitectureTests`。
- 影格、時間軸與來源時間換算須以既有 `FrameMath` 等型別處理；不得自行使用浮點近似取代影格精度規則。
- 任何時間軸編輯都需維持同軌不重疊、可留空白、入點包含／出點不包含等不變量。
- FFmpeg process 必須處理取消、逾時、整個行程樹終止、stdout／stderr 與暫存檔清理；避免 shell 字串拼接。
- LibVLC callback 與 WPF Dispatcher 的執行緒界線必須遵守；釋放播放器、影格、Bitmap、Stream 與背景工作。
- 不自行改變輸出影格率、色彩、音訊、倒放、圖片片段或已記錄的產品決策；規格未定義時先提出選項。
- 變更前檢查 `git status`、呼叫路徑及現有測試，不覆蓋使用者變更。

## Commit 與 PR 流程

1. 審查前先閱讀 `docs/CODE_REVIEW.md`，檢查 Core／App 影響與完整 Diff。
2. 每次 commit 前執行 `/code-review`；若目前環境沒有此指令，明確說明並逐項手動套用 `docs/CODE_REVIEW.md`，不可聲稱已執行。
3. Critical／High 問題先修正；需 FFmpeg 的整合測試不可用純單元測試結果取代。
4. 執行建置與測試，區分不需 FFmpeg 的測試與整合測試；WPF／LibVLC UI 另說明是否在 Windows 實機驗證。
5. PR 使用 `.github/PULL_REQUEST_TEMPLATE.md`；保留 lockfile 與相依套件更新的一致性。

## 驗證命令

```bash
dotnet build VideoEditor.slnx --configuration Release
dotnet test
dotnet test --filter "Category!=Integration"
```

完整整合測試需要 FFmpeg／ffprobe（含 libx264、libx265）。