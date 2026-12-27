# FastRemote 交接

**接力棒：** 進行中：Claude（1.0：每條連線一個 AppContainer）。2026-12-27 16:02（台灣時間）起。工作分支：claude/project-thread-42tvvt。

最後更新：2026-12-27，Claude。步驟見 [relay.md](relay.md)，歷程、決定與各項細節見 [handover/README.md](handover/README.md)。

## 現況

- 0.1.2 已交付（`5b354be`）。0.1.1 有安全問題，請改用 0.1.2。
- **1.0 還不能交付。** 鍵盤保護、憑證先核對、清單新格式、連線設定、一次加入多台、整理主機、全螢幕與獨立視窗都已接上工作分支。
- Windows 檢查 `check` 在 `be7d87c` 全部通過（run 52096641528）。`ime`、`ssh`、`low-sign-in` 在 `5b354be` 之後還沒跑。
- 每條連線一個 AppContainer：第 1 到 4 步完成，其中第 3 步實測後不需要（run 52097180239）；第 5 步進行中。之後的提交**未在 Windows 驗證**。設計見 [design/appcontainer.md](design/appcontainer.md)。

| 審查 | 範圍 |
|---|---|
| Fable | 到 `f908ec6`，沒有高風險。之後待 Fable 審查 |
| Gemini | 完整審查只到 `5b354be`。之後待 Gemini 審查 |

## 下一步

1. 完成隔離第 5 到 7 步。必量：遠端桌面元件在容器裡能否讀到 `CertHash`；讀不到時停下，不讓容器可寫，也不關掉憑證警告。
2. 處理 Fable 提出的項目。
3. 本機全部通過後，一次貼 `check-release`；通過後才貼 `run-low-sign-in`。
4. 請 Fable 複查這個階段並修正，再換手。SSH 與 SFTP、批次指令、VNC、總覽、外觀由下一棒做，見 [plan.md](plan.md)。
5. 出版前：原版程式登入一台真實 Windows 主機的證據；Fable 與 Gemini 完整審查；移除 `--selftest` 與 `--for-tests`。

## 不可以做

- 不合併到 `main`、不出版、不改儲存庫設定，都要使用者同意。
- 不放寬 NLA、`AuthenticationLevel`、憑證核對、低完整性與鍵盤保護，也不提供關閉隔離的開關。
- 不做本機轉送，也不用它核對憑證（TLS 1.3 的憑證是加密的，已實測）。1.0 連不到 `127.0.0.1` 這類位址，只顯示說明，清單資料保留。
- 掛鉤、監看按鍵、代打、剪貼簿、擷取畫面的攻擊測試維持「未量測」，不改說法重試，也不寫成已擋住。
- 不改 `KeyboardHookMode`，直到 Windows 上確認保護仍有效。磁碟分享不可用「全部分享」。
- 不為了通過而重跑，不跳過測試，不要求使用者幫忙試。不寫「已隔離」或「沙箱」。

## 未解決與待確認

- 待使用者回答：最舊的 Windows Server 版本、VNC 廠牌。答案不可放進儲存庫。
- 0.1.1 的中文輸入是否修好，還沒證實。
- SSH 與終端解析仍在主程式內，還沒隔離。
- 未驗證：兩個以上螢幕、負座標、混合縮放、實體鍵盤的 Ctrl+Alt+Break。
