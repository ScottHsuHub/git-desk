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
| 專案清單 | 第一次啟動匯入 SourceTree 書籤，可搜尋、只看有變更的、全部 Fetch、Clone、建立 repo。`●` 未提交、`↑` 未推送、`↓` 遠端較新 |
| 收起專案清單 | 按視窗左上角的按鈕或 Ctrl+B，整個側欄收起來，位置讓給分支圖；再按一次展開。下次啟動會記住 |
| 分頁 | 單擊專案開暫時分頁（斜體，會被下一個換掉），雙擊固定。下次啟動會還原 |
| 分支樹 | 本機、遠端、標籤、Stash、worktree、子模組；單擊跳到 commit，雙擊切換分支，右鍵是全部操作。「Fetch 並 Pull」一次下載並更新那個分支，不用先切換過去（沒切換過去的只做快轉）。把分支拖到另一條上，可以選合併或 rebase |
| 歷史與分支圖 | 所有分支的線圖，commit 上的標籤、本機分支、遠端分支全部顯示，標籤排最前面，放不下就換行；捲到底自動接著載入；可搜尋訊息、作者、路徑、程式內容、SHA；選兩筆會比較差異 |
| 只看或隱藏分支 | 在分支樹對分支、資料夾、遠端或標籤按右鍵，分支圖可以只看那幾條，或把它們藏起來；每個專案各自記住 |
| 復原 | 退回上一步：commit、切換、合併、Pull、rebase、重設、cherry-pick、revert、建立／刪除／改名本機分支。可以連續退，關掉程式就清空 |
| 衝突預先檢查 | 合併、rebase、Pull 之前先試算，列出可能衝突的檔案，不動工作目錄 |
| 分組 | 按「新分組」先建空的，再把專案拖進去；分組上按右鍵可以直接加入資料夾（能一次選多個）、改名、刪除。用 Ctrl 或 Shift 選多個專案，可以一起拖，或按右鍵「移到分組」。分組和專案的順序也用拖的，拖過專案順序後，可以在分組的右鍵選單改回依名稱排序 |
| Claude、Codex session | 專案清單會標出有幾個 session 開著（藍色是執行中、黃色是等你回覆）。「Session」頁列出這個專案的 session，顯示步驟、正在做什麼和最近的對話；右鍵可以複製接續指令 |
| 對 session 發問 | 在 Session 頁下方輸入問題（Ctrl+Enter 送出）接著問，或按「新提問」開新的。邊回答邊顯示，可以停止。**只會讀檔案，不會修改**；正開著的 session 會另開一份副本來問，原本的不受影響 |
| commit 右鍵 | 建分支、標籤、切換、合併、rebase、整理 commit（互動式 rebase）、重設、cherry-pick、revert、匯出 patch／zip、網頁開啟 |
| issue 連結 | commit 訊息裡的 `#12`、`feature/#12`、`群組/專案!45`、網址可以點，右鍵選單也有。網址依遠端位置推出來，GitHub 和 GitLab 的格式不同 |
| 工作區 | 暫存／取消／捨棄整個檔案或選取的行（選 `@@` 列等於整段）、commit、amend、完成後 Push |
| 檔案右鍵 | 檔案歷史、blame、外部比較、還原成某版本、另存、.gitignore、停止追蹤、解衝突選一邊 |
| 更多 | Reflog、套用 patch、worktree、建立 MR、姓名與 Email 設定、gc |

快捷鍵：Ctrl+P 搜尋專案、分支或操作、Ctrl+B 收起或展開專案清單、Ctrl+Z 復原上一步、F5 重新整理、Ctrl+1 工作區、Ctrl+2 歷史、Ctrl+3 Session、Ctrl+F 搜尋、Ctrl+Enter commit、Ctrl+W 關分頁。

每個執行過的指令和 git 的回應都在右下角「操作紀錄」，網址裡的帳密會遮掉。

設定存在 `%USERPROFILE%\.git-desk\settings.json`。帳密由 Git Credential Manager 處理，這個程式不經手。

## 程式結構（`src\GitDesk`）

| 檔案 | 內容 |
|---|---|
| `Git.cs` | 執行 git 的唯一入口。`Run*` 只讀；會改動 repo 的都走 `ExecAsync` |
| `History.cs` | commit、分支狀態、blame，以及分支圖排線 `GraphBuilder` |
| `DiffReader.cs`、`Patch.cs` | 分段讀 diff；部分暫存的 patch，全程處理原始位元組 |
| `Links.cs` | 找出訊息裡的 issue、MR 編號與網址 |
| `Agents.cs`、`Sqlite.cs` | 讀 Claude Code 和 Codex 的 session 紀錄（只讀） |
| `AgentAsk.cs` | 用 `claude`、`codex` 指令問一次：找指令、限制權限、邊讀輸出邊顯示；畫面在 `MainWindow.Ask.cs` |
| `Undo.cs` | 比較操作前後的分支位置，算出怎麼退回去 |
| `Palette.cs` | Ctrl+P 搜尋框 |
| `Ops.cs` | 多步驟或要特別小心的寫入操作、錯誤訊息的白話說明 |
| `Updater.cs` | 查 GitHub Release、下載並核對、啟動安裝檔；畫面在 `MainWindow.Update.cs` |
| `MainWindow.*.cs` | `History` 歷史與分支樹、`Work` 工作區、`Actions` 選單與對話框、`Filter` 只看或隱藏分支、`Undo` 復原、`Drag` 拖曳合併和調整專案清單、`Sessions` session 清單和進度 |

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

- 沒有 Git-flow 按鈕、Git LFS 管理、bisect、自訂動作、語法上色、深色主題、檔案樹狀檢視。
- 復原只處理本機：推送、捨棄變更、stash、標籤不能復原；hard 重設能找回 commit，但找不回沒提交的變更。在終端機或其他程式動過分支之後，之前的步驟就不能復原。
- 沒有指定分組就加入的專案，會先放在以上層資料夾命名的分組；這種分組空了會自動消失，自己取名的會留著。
- 分組的展開、收起只記到關閉程式為止。
- 拖曳合併只在左側的分支樹，不能拖分支圖上的標籤。
- rebase 的衝突檢查是用合併試算的，實際衝突的檔案可能不同。
- 隱藏的分支如果有標籤指著，commit 還是會出現，要連標籤一起隱藏。
- session 只讀 `%USERPROFILE%\.claude` 和 `.codex` 裡的紀錄（或 `CLAUDE_CONFIG_DIR`、`CODEX_HOME`）。沒有發問時，不會啟動 Claude 或 Codex，內容也不會傳出去。每 5 秒更新一次，縮到工作列時暫停。
- 這些是它們的內部格式，改版後可能讀不到；讀不到時會在 Session 頁說明，其他功能不受影響。
- 從上層資料夾開的 session，要在專案裡執行過指令或改過檔案，才會算在那個專案；其他的到「所有資料夾」看。在 Claude 桌面版封存的 session 仍會列出。Codex 沒有「已開啟」的狀態，也沒有步驟清單。
- 發問用的是電腦上裝好、登入好的 `claude` 或 `codex` 指令，算在你自己的帳號和額度；問題和它讀到的檔案內容會照平常使用那樣送給它們的服務。對話越長，每問一次用得越多。
- 發問只能讀。Claude 只開放讀檔和搜尋，不能執行指令；Codex 用唯讀沙箱；兩邊都不載入外部連接工具。要改檔案請用「複製接續指令」回到原本的工具。
- 發問時不載入專案自己的 Claude 設定（包含 `CLAUDE.md` 和 hook），避免打開別人的專案就執行裡面的東西，所以回答可能不知道專案規則。
- Codex 看不出 session 有沒有開著，只要 Codex 正在執行，就一律用副本來問。封存的 Codex 對話要先按「取消封存」才能問。帳號不能再用原本的模型時，會換成第一個可用的並說明。
- 對話只列最近 20 段，最新的回答最多顯示 2 萬字；在段落上按右鍵可以複製。回答照原樣顯示，不會排版 Markdown。
- 像 `TKT#12` 這種前面緊接英數字的編號，只有前面是清單裡的專案名稱才會變成連結，避免把其他系統的單號連錯。
- 含合併 commit 的範圍不能用「整理 commit」。
- 改名的檔案、未追蹤的檔案只能整個暫存，不能只暫存幾行。
- 只有換行格式不同的行，看起來會是兩行一樣的內容。
- 單行超過 6,000 bytes 會截斷顯示（不影響暫存）；UTF-16 檔案會被當成二進位。

## 授權

Git Desk 以 [MIT](LICENSE) 授權。
