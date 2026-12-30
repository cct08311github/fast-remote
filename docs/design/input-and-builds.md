# 1.0 鍵盤與建置驗收

## 鍵盤與提示

[KeyboardTarget](../../src/FastRemote.Core/KeyboardTarget.cs) 記住本機視窗、要求焦點的連線、正在回答的提示及答完後的返回目標。[Keyboard.Reconcile](../../src/FastRemote.App/Keyboard.cs) 在處理點擊與視窗切換後，依 Windows 回報的焦點、作用中視窗、前景視窗依序判定按鍵送往哪裡。

| 操作 | 應看見的結果 |
| --- | --- |
| 切換頁籤、搜尋、在主程式回答問題 | 先收回舊焦點。搜尋和提問期間，背景連線不得取得輸入。視窗已關閉時改用可用的主視窗。 |
| Windows 出現憑證等提示 | 提示留在畫面上供人判讀。出現本身不會結束連線。可辨識且位置穩定的提示經滑鼠點選後才能保有焦點。同程序的其他提示也須分開判斷。 |
| 答覆提示 | 只在原連線仍適用時返回。期間關閉頁籤、開啟搜尋或選了另一個視窗，先前的返回要求不能取代新選擇。 |
| 輸入中文 | 沒有取得鍵盤的輸入法候選窗依既有規則處理。主程式文字欄位與遠端畫面內的輸入分別驗收。 |
| 視窗蓋到環境識別列、分頁列或狀態列 | 保留移動、重查與中止條件。拖曳及程式自行隱藏的列依原規則判斷。 |

[計次](../../src/FastRemote.Core/GrabRule.cs)、[點擊與輸入法](../../src/FastRemote.Core/PromptRule.cs)、[識別列](../../src/FastRemote.Core/BarRule.cs) 與 [Windows 必查項目](../../tests/FastRemote.WindowsCheck/Necessary.cs) 保留原有上限。正常提示仍由使用者決定。主程式第一次詢問、記住憑證及變更警告的流程不變。

## 驗收界線

跨平台單元測試可以檢查焦點歸屬、取消、重試和計次。實際視窗順序、遠端輸入與低權限登入須看同一提交的 Windows 檢查。輸入法的對照組沒有生效時記為「無法判定」。未量測的環境不列為通過。

## 檢查版與正式版

從同一份原始碼執行 [Windows build](../../.github/workflows/windows.yml)，使用相同的 SDK、鎖定套件、Native AOT 發佈與打包步驟，兩版的中間檔與成品分開存放。

| 成品 | 驗收範圍 |
|---|---|
| `FastRemote-trial` 檢查版 | 僅 `-p:FastRemoteChecks=true` 編入自我測試。保留全部原有檢查，含輸入法、SSH 與後續低權限登入。 |
| `FastRemote-release` 正式版候選 | 預設建置。打包後實際開關主視窗、驗證 RDP 子程序在低完整性與獨立容器內回應。另用測試機的臨時帳號，檢查正常登入、斷線和密碼錯誤只嘗試一次。 |

[正式版檢查](../../tests/FastRemote.WindowsCheck/ReleaseCheck.cs)同時掃描兩份執行檔的 UTF-8 與 UTF-16 字串。檢查版必須找得到 `--selftest` 與 `--for-tests`，正式版必須找不到。正式版只接受一般啟動及單一的 `--rdp-session` 子程序參數。傳入測試參數須以代碼 2 結束，不得建立測試目錄。

[配對紀錄](../../tests/FastRemote.WindowsCheck/ReleasePair.cs)包含提交、Windows 執行編號及兩份套件中每個檔案的 SHA-256。測試前記錄、上傳前重算，[低權限檢查](../../.github/workflows/low-sign-in.yml)下載後再核對。核對失敗就停止。發佈前仍須依 [AGENTS.md](../../AGENTS.md) 完成驗收與審查。

**限制**　Windows 不接受低完整性程序登入同一台電腦，故正式版的本機登入以一般完整性測試。這項結果和容器啟動的結果分開記錄。檢查版如須改動協商設定才登入，也不能代替原設定下由正式版低完整性容器登入另一台 Windows 的驗證。
