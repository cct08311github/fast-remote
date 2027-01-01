# FastRemote 交接

**接力棒**　進行中（送審凍結）。Codex，2027-01-01 20:53 +08:00。[#35 登記](https://github.com/cct08311github/fast-remote/issues/35#issuecomment-8270090844)。`codex/35-log-revision` 從 `f323d38` 開出，已同步 `main` 的 `3dc987c`。合併後由最新主線接手。

## 現況

- 0.2.0.1 修正清單保全、匯入、終端、分頁、連線提示和日誌。版本說明已指定版本，合併會啟動發佈。以 [GitHub 發佈紀錄](https://github.com/cct08311github/fast-remote/releases)核對實際狀態。
- [#42](https://github.com/cct08311github/fast-remote/issues/42) 的 [#50](https://github.com/cct08311github/fast-remote/pull/50) 已合併。保留[交接及驗收歷程](https://github.com/cct08311github/fast-remote/blob/3dc987c546dec8f2de7fa822054f299dcea59ca6/docs/HANDOFF.md)。`1a7d983` 的 Windows、SSH、注音和低權限登入檢查通過，不能代替本版驗收。
- #35 固定 [fast-common 的 #25](https://github.com/cct08311github/fast-common/pull/25) 驗收過的 `40ea51434aad8f9f46bd3e7ea3bfe74cba5bfe16`，與合併後 `96423b7` 內容相同。只引用 C# 日誌，保留完整四碼，中斷記錄使用本次啟動版本。舊紀錄不補寫第四碼。
- 本批經限時授權，臺北時間 2027-01-03 16:00 前暫免 ai-review 全版及差異審查，未審部分不列通過。保留舊報告及停止紀錄，含 `453b27e` 之後的既有報告，不重送。獨立 Code Review、安全檢查及驗收照常。期限後恢復原規則。

## 下一步

1. 核對 [#35](https://github.com/cct08311github/fast-remote/issues/35) 及對應 PR 的驗收和審查。保留 #43 跨機驗收及 #47 量測。新功能暫緩。
2. [發佈前](release.md)確認當次授權、同一提交的 [兩種建置](design/input-and-builds.md) 和 `pair.sha256`、注音、登入、關閉與封裝。調整協商的檢查版無法證明原設定跨機可用。發佈後核對標籤、檔案與來源證明。
3. 1.0 仍待審。見[規範](../AGENTS.md)、[接力](relay.md)、[工作順序](release-1.0.md)與[歷程](handover/README.md)。

## 不可以做

- 沒有使用者當次同意，不合併、不發佈、不改儲存庫設定。按當次授權核對審查與驗收範圍。
- 不放寬 NLA、`AuthenticationLevel`、憑證核對、低完整性與鍵盤保護，也不提供關閉隔離的開關。
- 不做本機轉送。1.0 連不到 `127.0.0.1` 這類位址，只顯示說明，清單資料保留。
- 掛鉤、監看按鍵、代打、剪貼簿、擷取畫面的攻擊測試維持「未量測」，不改說法重試，也不寫成已擋住。
- 不改 `KeyboardHookMode`，直到 Windows 上確認保護仍有效。磁碟分享不可用「全部分享」。
- 不為了通過而重跑，不跳過測試，不要求使用者幫忙試。不寫「已隔離」或「沙箱」。

## 未解決與待確認

- `858ae84` 注音證據限代管 Windows 的對照框與四欄。遠端候選字、倉頡、速成與真實操作仍待確認。
- 寫進 1.0 說明：程式關閉時容器可能留到下次啟動才清；從 0.1.2 升級後的預設值。
- SSH 與終端解析仍在主程式內，還沒隔離。
- 未驗證：兩個以上螢幕、負座標、混合縮放、實體鍵盤的 Ctrl+Alt+Break、連到這台電腦的區域網路位址時的說明。
