# FastRemote 交接

**接力棒：** 進行中，Claude，2026-12-30（送審凍結）。只做 fast-common 換到定案版，分支 `claude/project-thread-lycjwt`。併回工作分支 `codex/35-log-candidate` 之後，這一項就算完成，視為可接手（Codex 主責），#35。Windows 檢查與審查的結果寫在併回的 PR。

**審查規則已更新（使用者 2026-12-29）：** 最多三輪，只剩低風險時列清單一次決定，合併和發佈前先問。見 [AGENTS.md](../AGENTS.md) 的「審查與交付」。

**fast-common 已換到定案版** `f60e38acaaefc259b5db16d2c0125065ba5cc706`（取代候選版 `f4ea945`）。複製後執行 `git submodule update --init`。兩邊都用 .NET SDK 10.0.116。這個工具只用到它的 `log/csharp`，兩版之間沒有差異，所以程式不用改。

**不可發佈。** 主線尚未完成全版審查。全版審查通過前不合併到 `main`。合併前須有對應版本的 ai-review 收據與必要檢查。

步驟見 [relay.md](relay.md)，歷程、決定與各項細節見 [handover/README.md](handover/README.md)，SSH 見 [handover/ssh.md](handover/ssh.md)，分割畫面見 [handover/split-view.md](handover/split-view.md)。

## 現況

- #35 錯誤日誌（[說明](handover/README.md)）：本機鎖定還原、Release 建置通過。FastRemote 1,584 項通過，日誌 35 項通過、2 項限 Windows。已做 Code Review 並複驗。
- 換版前的 `522c5f3`：[Windows 檢查 52530500253](https://github.com/cct08311github/fast-remote/actions/runs/52530500253) 的三項（`build`、`ime`、`ssh`）全部通過，含強制中斷後的日誌檢查。低權限登入還沒在整合日誌後的版本跑過。
- 換版後：本機鎖定還原、Release 建置通過。FastRemote 1,584 項：1,582 項通過，另 2 項要求資料夾不可寫，以 root 執行會失敗，改用一般帳號單獨執行就通過。日誌 35 項通過、2 項限 Windows。
- 推送檢查（`.githooks/pre-push`）固定的版本也換到定案版。用它查過全部歷史，沒有發現。在 Linux 與 [Windows](https://github.com/cct08311github/fast-remote/actions/runs/52567282879) 實際推送試過：正常內容放行、假金鑰擋下、下載到的檔案不符時停下、兩個工作樹同時推送。
- 0.1.2 已交付（`5b354be`）。1.0 尚未交付。[連線隔離](handover/isolation.md)、SSH 與分割畫面分別在 `25577a7`、`631da48`、`0c341ac` 通過四項檢查。

| 審查 | 範圍 |
|---|---|
| ai-review | #35 錯誤日誌：待審查，尚未取得完整收據。 |
| Fable | 到 `c42e94f`（差異；`1dbc19f` 只改檢查的連線計數，由主代理讀過），紀錄見 [reviews/fable-0.1.md](reviews/fable-0.1.md) |
| ai-review | 連線隔離這一段（`b42c49f` 之後）：結果看合回工作分支的 PR |
| ai-review | SSH 階段與分割畫面（`453b27e` 之後）：待審查，前兩輪的發現已修，第三輪未送 |
| ai-review 全版審查 | 待審查；出版前要通過 |

## 下一步

1. 做完不公開安全待辦裡「第三輪前」的項目，再送第三輪 ai-review（從 `453b27e` 起整批）。
2. VNC、總覽、外觀，見 [plan.md](plan.md)。
3. 錯誤日誌（#35）：併到 `main` 前要在同一提交依序通過 `windows.yml` 和 `low-sign-in.yml`，並有審查收據。
4. 出版前：原版登入一台真實 Windows 主機的證據；全版 ai-review 通過；移除 `--selftest` 與 `--for-tests`；完成不公開的安全待辦（使用者的專案檔案裡）；連線時間上限的有無容器對照。

## 不可以做

- 不發佈、不改儲存庫設定。#35 在全版審查通過前不併入 `main`。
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
