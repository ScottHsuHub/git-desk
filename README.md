# Git Desk

取代 SourceTree 的 Windows 版控工具。重點是大量變更時不會卡住，以及一次管理很多專案。

## 安裝

從 [Releases](https://github.com/ScottHsuHub/git-desk/releases/latest) 下載 `GitDesk-Setup-<版本>.exe`。內附 .NET，但要先有 Git for Windows。安裝檔沒有數位簽章，Windows 擋下時按「其他資訊」→「仍要執行」。

安裝版每次開啟會查一次新版，問過才下載；大小和 SHA-256 與 GitHub 公告的相符才會安裝。查詢只讀取公開的 Release 資訊，不傳送專案資料。也可以按「更多」→「檢查更新」。

## 從原始碼執行

需要 .NET SDK 10 以上和 Git for Windows。在這個資料夾執行：

```powershell
dotnet run --project src\GitDesk -c Release
```

編譯過一次之後，可以直接開 `src\GitDesk\bin\Release\net10.0-windows\GitDesk.exe`。

## 功能

| 區塊 | 內容 |
|---|---|
| 專案清單 | 第一次啟動匯入 SourceTree 書籤，可分組、搜尋、只看有變更的、全部 Fetch、Clone、建立 repo。`●` 未提交、`↑` 未推送、`↓` 遠端較新 |
| 分頁 | 單擊專案開暫時分頁（斜體，會被下一個換掉），雙擊固定。下次啟動會還原 |
| 分支樹 | 本機、遠端、標籤、Stash、worktree、子模組；單擊跳到 commit，雙擊切換分支，右鍵是全部操作 |
| 歷史與分支圖 | 所有分支的線圖，捲到底自動接著載入；可搜尋訊息、作者、路徑、程式內容、SHA；選兩筆會比較差異 |
| commit 右鍵 | 建分支、標籤、切換、合併、rebase、整理 commit（互動式 rebase）、重設、cherry-pick、revert、匯出 patch／zip、網頁開啟 |
| issue 連結 | commit 訊息裡的 `#12`、`feature/#12`、`群組/專案!45`、網址可以點，右鍵選單也有。網址依遠端位置推出來，GitHub 和 GitLab 的格式不同 |
| 工作區 | 暫存／取消／捨棄整個檔案或選取的行（選 `@@` 列等於整段）、commit、amend、完成後 Push |
| 檔案右鍵 | 檔案歷史、blame、外部比較、還原成某版本、另存、.gitignore、停止追蹤、解衝突選一邊 |
| 更多 | Reflog、套用 patch、worktree、建立 MR、姓名與 Email 設定、gc |

快捷鍵：F5 重新整理、Ctrl+1 工作區、Ctrl+2 歷史、Ctrl+F 搜尋、Ctrl+Enter commit、Ctrl+W 關分頁。

每個執行過的指令和 git 的回應都在右下角「操作紀錄」，網址裡的帳密會遮掉。

設定存在 `%USERPROFILE%\.git-desk\settings.json`。帳密由 Git Credential Manager 處理，這個程式不經手。

## 程式結構（`src\GitDesk`）

| 檔案 | 內容 |
|---|---|
| `Git.cs` | 執行 git 的唯一入口。`Run*` 只讀；會改動 repo 的都走 `ExecAsync` |
| `History.cs` | commit、分支狀態、blame，以及分支圖排線 `GraphBuilder` |
| `DiffReader.cs`、`Patch.cs` | 分段讀 diff；部分暫存的 patch，全程處理原始位元組 |
| `Links.cs` | 找出訊息裡的 issue、MR 編號與網址 |
| `Ops.cs` | 多步驟或要特別小心的寫入操作、錯誤訊息的白話說明 |
| `Updater.cs` | 查 GitHub Release、下載並核對、啟動安裝檔；畫面在 `MainWindow.Update.cs` |
| `MainWindow.*.cs` | `History` 歷史與分支樹、`Work` 工作區、`Actions` 選單與對話框 |

開發時要注意：

- 每啟動一個 git 程序約 0.2～0.4 秒，開專案時的指令數直接影響速度，見 `SnapshotAsync`。
- `--literal-pathspecs` 只能用在自己帶路徑的指令。它會傳給子程序，會弄壞 `stash -u` 和使用者的 hook。
- 取消暫存一定要帶路徑。不帶路徑的 `git reset` 會清掉進行中的合併。

## 測試與量測

測試都在暫存資料夾的 repo 上跑，不碰真的專案：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File test.ps1
```

環境變數 `GITDESK_SHOTS=<資料夾>` 會存下畫面；`GITDESK_TEST_RECYCLE=1` 會多測資源回收筒（會留下一個小檔案）。

量測模式開真的視窗走一遍，只讀，把耗時、畫面停頓和截圖存到輸出資料夾（專案要在清單裡）：

```powershell
src\GitDesk\bin\Release\net10.0-windows\GitDesk.exe --bench <repo> <commit> <輸出資料夾> [檔案路徑...]
```

## 發佈新版

自動更新靠 Release 的固定格式：標籤是 `v<主.次.修訂>`，附檔一定要叫 `GitDesk-Setup-<同一個版本>.exe`，不能是草稿或 prerelease。版本號要比上一版大。

## 還沒有的功能與已知限制

- 沒有 Git-flow 按鈕、Git LFS 管理、bisect、自訂動作、語法上色、拖曳合併、深色主題、檔案樹狀檢視。
- 像 `TKT#12` 這種前面緊接英數字的編號，只有前面是清單裡的專案名稱才會變成連結，避免把其他系統的單號連錯。
- 含合併 commit 的範圍不能用「整理 commit」。
- 改名的檔案、未追蹤的檔案只能整個暫存，不能只暫存幾行。
- 只有換行格式不同的行，看起來會是兩行一樣的內容。
- 單行超過 6,000 bytes 會截斷顯示（不影響暫存）；UTF-16 檔案會被當成二進位。
