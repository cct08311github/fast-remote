# FastRemote 交接

**接力棒：** 進行中：Claude（1.0 之前的兩項實驗）。2026-12-25 12:45（台灣時間）起。工作分支：claude/project-thread-42tvvt。做到哪裡、下一步是什麼，看 [`docs/handover/README.md`](handover/README.md)。

最後更新：2026-12-25，Claude。接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)。

## 現況

**進度只更新在工作分支的 [`docs/handover/README.md`](https://github.com/cct08311github/fast-remote/blob/claude/project-thread-42tvvt/docs/handover/README.md)，接手時先讀它。** 下面是 2026-12-25 的摘要，不一致時以那一頁為準。

- **0.1.2 安全版可以交付：`5b354be`**，Windows 檢查與低權限登入檢查全部通過。說明在 [`docs/releases/0.1.2.md`](releases/0.1.2.md)。還沒連過另一台真實的 Windows 主機。
- 0.1.1（`3448fb9`）有安全問題：惡意主機若攻破 RDP 連線程序，能讀到使用者的檔案與已存密碼。請改用 0.1.2。
- 1.0 做到一半的資料層在工作分支的 `docs/handover/1.0-data-layer.patch`（基準 `b4563f9`，已試過能套用）。459 項單元測試通過，還沒做 Windows 檢查與安全審查。
- 審查：Gemini 八輪、Fable 十輪與內部安全審查都已完成，紀錄在 `docs/reviews/`。

## 下一步

1. 兩項實驗（憑證改變時會不會先送出密碼；每條連線有自己的身分），見上述那一頁。
2. 使用者試用 0.1.2 後的回報。剩餘風險：使用者的其他文件、`.ssh` 金鑰、Windows 認證管理員、剪貼簿與畫面，連線程序仍讀得到。不可寫成「已隔離」。
3. 1.0，照 `docs/plan.md` 的順序：RDP 日常使用、整理主機、SSH 與 SFTP、批次指令、VNC、總覽與分割畫面、外觀。
4. 接上全家桶的 `search`（只回編號、名稱、群組）與 `open_item`（只選取，不連線），對外介面要另做安全審查。
5. 正式版前移除 `--selftest` 與 `--for-tests`；驗證不支援 NLA 的主機、DLL 植入與螢幕閱讀器。

## 已定案，不重議

| 決定 | 原因 |
|---|---|
| 密碼加密儲存（DPAPI），不提供顯示或複製密碼 | 公司允許儲存，但必須加密 |
| 1.0 不做跳板機、遠端桌面閘道、連接埠轉送 | 使用者的連線用不到 |
| RDP 維持每台一個獨立程序，並預先備好一個 | 安全隔離；公司電腦啟動程式本身就慢 |
| 隔離採低完整性等級加標籤 | 受限權杖六種組合登入時都當掉；AppContainer 還沒有登入成功的證據 |
| 不照抄現用軟體；預設值以實用為準 | 使用者要求 |
| 「從保險箱取用」帳號等 FastVault 重新設計後才做 | 目前的設計擋不住被攻破的連線程序 |

## 未解決與待確認

- 待使用者回答：最舊的 Windows Server 版本、VNC 廠牌；去除密碼的 Remote Desktop Organizer 設定檔。這些資料不可放進儲存庫。
- 0.1.1 的中文輸入是否修好，還沒證實。
- SSH 與終端解析仍在主程式內，還沒隔離。
