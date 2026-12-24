# BoardPeek

爐石英雄戰場小工具：滑鼠移到左側對手頭像，就顯示他上次的陣容。單人、雙人都能用，只支援 Windows。

## 使用

1. 到 Releases 下載最新的 `BoardPeek.zip`，解壓縮後執行 `BoardPeek.exe`。
2. 第一次使用時，如果爐石的記錄功能沒開，它會先問過你再打開。改完要重開爐石。
3. 進英雄戰場，打過某位對手後，把滑鼠移到他的頭像上。

顯示成隔壁的人時，按「調整頭像位置」，把 8 格方框對準頭像，連點兩下存檔。

## 它會做什麼

- 讀爐石自己寫的 `Power.log`，不讀遊戲記憶體
- 從 art.hearthstonejson.com 下載卡圖
- 不上傳任何資料
- 執行經過寫在 `%LocalAppData%\BoardPeek\boardpeek.log`

這不是暴雪的官方工具。

## 程式

- `src/Core.cs`：讀記錄、記住陣容
- `src/App.cs`：視窗和畫面
- 推送 `v` 開頭的標籤，會自動編譯並發佈新版
