# FastRemote 交接

**接力棒：** 進行中，Codex，2026-12-30 11:28（UTC+8）接手 #35。目前在 `codex/38-release-builds`，接續 `codex/22-keyboard-focus` 的 `b5d2b1a`。#37 已併入 #35，#31 仍是草稿，內容已包含在 #35。

**1.0 待審，不可發佈。** 全版審查通過前不合併到 `main`。合併與發佈各自先問。見 [AGENTS.md](../AGENTS.md)、[接力規則](relay.md)、[工作順序](release-1.0.md)與[歷程](handover/README.md)。

## 現況

- #22 [鍵盤焦點](design/input-and-builds.md) 已整合。SDK 10.0.116，接棒時 1,584 項通過，調整後 1,598 項通過。
- #38 檢查版與正式版分開編譯。本機 Release 1,609 項通過。Windows x64 受控組件建置成功，原生程式驗收與正式審查待做。
- #35 錯誤日誌已整合。fast-common 固定 `f60e38acaaefc259b5db16d2c0125065ba5cc706`，複製後執行 `git submodule update --init`。
- 舊版 `fc6418b` 的 [Windows](https://github.com/cct08311github/fast-remote/actions/runs/52567543023) 和[低權限登入](https://github.com/cct08311github/fast-remote/actions/runs/52571751104)工作成功，但 IME 無法判定。另一版 `04f2c74` 的 [IME](https://github.com/cct08311github/fast-remote/actions/runs/52575927000) 才有主程式欄位輸入成功的證據。
- 0.1.2 已交付（`5b354be`）。[連線隔離](handover/isolation.md)、[SSH](handover/ssh.md)、[分割畫面](handover/split-view.md) 的歷史證據不能代替新版驗收。

| 審查 | 範圍 |
|---|---|
| ai-review | #37 換版與 fast-common 定案版：1 輪通過。#35 錯誤日誌的整合部分：待審查，併入第三輪或全版審查。 |
| Fable | 到 `c42e94f`（差異；`1dbc19f` 只改檢查的連線計數，由主代理讀過），紀錄見 [reviews/fable-0.1.md](reviews/fable-0.1.md) |
| ai-review | 連線隔離這一段（`b42c49f` 之後）：結果看合回工作分支的 PR |
| ai-review | SSH 階段與分割畫面（`453b27e` 之後）：待審查，前兩輪的發現已修，第三輪未送 |
| ai-review 全版審查 | 待審查；出版前要通過 |

## 下一步

接續 [release-1.0.md](release-1.0.md) 第 2 項。先跑同一提交的 Windows 與低權限檢查，核對兩份成品後才更新雜湊規則。第三輪送審前核對非公開清單。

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
