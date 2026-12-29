# FastRemote 交接

**接力棒：** 可接手（2026-12-30，交給 Codex 主責）。使用者的決定：不限一項任務，目標是發佈正式版。全部剩餘工作與順序在 [release-1.0.md](release-1.0.md)。

**從哪裡接：** 工作分支是 `codex/35-log-candidate`（#35）。fast-common 換版已由 [PR #37](https://github.com/cct08311github/fast-remote/pull/37) 併入（`94edcf6`）。這份交接在 `claude/project-thread-lycjwt`，只比工作分支多文件，先快轉過去再接手。PR #31 仍是草稿，未併入 `main`，內容已包含在工作分支裡。

**審查規則（使用者 2026-12-29）：** 最多三輪，只剩低風險時列清單一次決定，合併和發佈前先問。見 [AGENTS.md](../AGENTS.md) 的「審查與交付」。

**fast-common 已換到定案版** `f60e38acaaefc259b5db16d2c0125065ba5cc706`（取代候選版 `f4ea945`）。複製後執行 `git submodule update --init`。兩邊都用 .NET SDK 10.0.116。這個工具只用到它的 `log/csharp`，兩版之間沒有差異，所以程式不用改。

**不可發佈。** 主線尚未完成全版審查。全版審查通過前不合併到 `main`。合併前須有對應版本的 ai-review 收據與必要檢查。

步驟見 [relay.md](relay.md)，歷程、決定與各項細節見 [handover/README.md](handover/README.md)，SSH 見 [handover/ssh.md](handover/ssh.md)，分割畫面見 [handover/split-view.md](handover/split-view.md)。

## 現況

- #35 錯誤日誌（[說明](handover/README.md)）：已整合，做過 Code Review 並複驗。
- 換版後的 `fc6418b`（和合併後的 `94edcf6` 內容相同）：[Windows 檢查](https://github.com/cct08311github/fast-remote/actions/runs/52567543023)的 `build`、`ime`、`ssh` 與[低權限登入](https://github.com/cct08311github/fast-remote/actions/runs/52571751104)全部通過。`ime` 通過只代表「無法判定」。
- 本機：鎖定還原、Release 建置通過。FastRemote 1,584 項中 1,582 項通過，另 2 項要求資料夾不可寫，以 root 執行會失敗，改用一般帳號單獨執行就通過。日誌 35 項通過、2 項限 Windows。
- 推送檢查（`.githooks/pre-push`）固定的版本也換到定案版。用它查過全部歷史，沒有發現。在 Linux 與 [Windows](https://github.com/cct08311github/fast-remote/actions/runs/52567282879) 實際推送試過：正常內容放行、假金鑰擋下、下載到的檔案不符時停下、兩個工作樹同時推送。
- 0.1.2 已交付（`5b354be`）。1.0 尚未交付。[連線隔離](handover/isolation.md)、SSH 與分割畫面分別在 `25577a7`、`631da48`、`0c341ac` 通過四項檢查。

| 審查 | 範圍 |
|---|---|
| ai-review | #37 換版與 fast-common 定案版：1 輪通過。#35 錯誤日誌的整合部分：待審查，併入第三輪或全版審查。 |
| Fable | 到 `c42e94f`（差異；`1dbc19f` 只改檢查的連線計數，由主代理讀過），紀錄見 [reviews/fable-0.1.md](reviews/fable-0.1.md) |
| ai-review | 連線隔離這一段（`b42c49f` 之後）：結果看合回工作分支的 PR |
| ai-review | SSH 階段與分割畫面（`453b27e` 之後）：待審查，前兩輪的發現已修，第三輪未送 |
| ai-review 全版審查 | 待審查；出版前要通過 |

## 下一步

照 [release-1.0.md](release-1.0.md) 的順序做：收斂保護與測試的做法 → 補審已合併的部分 → 還沒做的功能 → 出版前的證據 → 全版審查與發佈。

使用者 2026-12-30 決定：連線跳出 Windows 提示時維持現在的做法，不自動中斷；保護停止加新層，只在不減少保護的前提下整理（第 1 項，可以動工）。測試指令分成檢查版與正式版（第 2 項，可以動工）。兩項都要在整批送審之前做完。

## 不可以做

- 沒有使用者當次同意，不合併、不發佈、不改儲存庫設定。#35 在全版審查通過前不併入 `main`。
- 不放寬 NLA、`AuthenticationLevel`、憑證核對、低完整性與鍵盤保護，也不提供關閉隔離的開關。
- 不做本機轉送。1.0 連不到 `127.0.0.1` 這類位址，只顯示說明，清單資料保留。
- 掛鉤、監看按鍵、代打、剪貼簿、擷取畫面的攻擊測試維持「未量測」，不改說法重試，也不寫成已擋住。
- 不改 `KeyboardHookMode`，直到 Windows 上確認保護仍有效。磁碟分享不可用「全部分享」。
- 不為了通過而重跑，不跳過測試，不要求使用者幫忙試。不寫「已隔離」或「沙箱」。

## 未解決與待確認

- 待使用者回答：最舊的 Windows Server 版本、VNC 廠牌。答案不可放進儲存庫。
- 中文輸入：在 GitHub 的 windows-2025 上，微軟注音打進主程式四個欄位都成功（2026-12-30）。使用者的電腦上是否修好，還沒證實。連線中用本機注音打字時，沒有出現本機的候選字視窗；倉頡、速成與真機沒有量。
- 寫進 1.0 說明：程式關閉時容器可能留到下次啟動才清；從 0.1.2 升級後的預設值。
- SSH 與終端解析仍在主程式內，還沒隔離。
- 未驗證：兩個以上螢幕、負座標、混合縮放、實體鍵盤的 Ctrl+Alt+Break、連到這台電腦的區域網路位址時的說明。
