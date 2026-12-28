# FastRemote 交接

**接力棒：** 可接手（Claude 主責）。上一棒在 `claude/project-thread-e8apdg` 修正 `453b27e` 之後整批審查的發現；這個檔案出現在工作分支 `claude/project-thread-42tvvt` 上時，代表複審已通過並合回。合回前不要在那個分支上提交，以免收據失效。

步驟見 [relay.md](relay.md)，歷程、決定與各項細節見 [handover/README.md](handover/README.md)，SSH 見 [handover/ssh.md](handover/ssh.md)，分割畫面見 [handover/split-view.md](handover/split-view.md)。

## 現況

- 0.1.2 已交付（`5b354be`）。0.1.1 有安全問題，請改用 0.1.2。
- **1.0 還不能交付。** 鍵盤保護、憑證先核對、清單新格式、連線設定、一次加入多台、整理主機、全螢幕與獨立視窗、每條連線一個 AppContainer 都已接上。
- SSH 階段做完終端機補齊、雙欄檔案傳輸、批次指令；`631da48` 的 `build`、`ime`、`ssh`、`low-sign-in` 都通過。
- 分割畫面做完；`0c341ac` 的 `build`、`ime`、`ssh`、`low-sign-in` 都通過。
- 整批審查 SSH 階段與分割畫面後的修正都做完；改動與限制寫在 [handover/ssh.md](handover/ssh.md)。最後提交的檢查編號寫在合回工作分支的 PR。
- 連線隔離階段完成：
  - 單元測試 1079 項；`build`、`ime`、`ssh` 與 `low-sign-in` 在 `25577a7` 通過（run 52143950443、52147221261），之後的小修由合回工作分支的 PR 記錄檢查結果。
  - 證據與說明見 [handover/isolation.md](handover/isolation.md)。
- 合回工作分支的 PR 要先有 ai-review 的審查收據；收據跟著提交走，送審後不再加提交。

| 審查 | 範圍 |
|---|---|
| Fable | 到 `c42e94f`（差異；`1dbc19f` 只改檢查的連線計數，由主代理讀過），紀錄見 [reviews/fable-0.1.md](reviews/fable-0.1.md) |
| ai-review | 連線隔離這一段（`b42c49f` 之後）：結果看合回工作分支的 PR |
| ai-review | SSH 階段與分割畫面（`453b27e` 之後）：結果看合回工作分支的 PR |
| ai-review 全版審查 | 待審查；出版前要通過 |

## 下一步

1. VNC、總覽、外觀，見 [plan.md](plan.md)。
2. 併入錯誤日誌（PR 31），等 `fast-common` 最終提交審過。
3. 出版前：原版登入一台真實 Windows 主機的證據；全版 ai-review 通過；移除 `--selftest` 與 `--for-tests`；完成不公開的安全待辦（使用者的專案檔案裡）；連線時間上限的有無容器對照。

## 不可以做

- 不合併到 `main`、不出版、不改儲存庫設定，都要使用者同意。
- 不放寬 NLA、`AuthenticationLevel`、憑證核對、低完整性與鍵盤保護，也不提供關閉隔離的開關。
- 不做本機轉送。1.0 連不到 `127.0.0.1` 這類位址，只顯示說明，清單資料保留。
- 掛鉤、監看按鍵、代打、剪貼簿、擷取畫面的攻擊測試維持「未量測」，不改說法重試，也不寫成已擋住。
- 不改 `KeyboardHookMode`，直到 Windows 上確認保護仍有效。磁碟分享不可用「全部分享」。
- 不為了通過而重跑，不跳過測試，不要求使用者幫忙試。不寫「已隔離」或「沙箱」。

## 未解決與待確認

- 待使用者回答：最舊的 Windows Server 版本、VNC 廠牌。答案不可放進儲存庫。
- 0.1.1 的中文輸入是否修好，還沒證實。中文候選字視窗若反覆落在受保護的列上，會不會被移走或讓連線被中止，要用真機看。
- 寫進 1.0 說明：程式關閉時容器可能留到下次啟動才清；從 0.1.2 升級後的預設值。
- SSH 與終端解析仍在主程式內，還沒隔離。
- 未驗證：兩個以上螢幕、負座標、混合縮放、實體鍵盤的 Ctrl+Alt+Break、連到這台電腦的區域網路位址時的說明。
