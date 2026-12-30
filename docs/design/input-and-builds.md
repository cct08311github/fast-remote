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

## 注音輸入的判讀

#19 的 [Windows 工作](../../.github/workflows/windows.yml)只在 GitHub 代管的 windows-2025 環境中[準備繁體中文基本功能](../../tools/prepare-ime.ps1)。已安裝就沿用，否則只加入該項功能並讀回狀態。需要重新啟動或仍未安裝時停止。其他工作不必改輸入法。

[輸入檢查](../../tests/FastRemote.WindowsCheck/Ime.cs)先在 Windows 文字框輸入「中文」，再看名稱、備註、搜尋、終端四個欄位。檢查也會核對主程式與連線程序的延伸功能設定。以這次執行的 `facts.txt` 和結論為準。

| 結果 | 結束代碼 | 判讀 |
|---|---|---|
| PASSED | 0 | Windows 對照框與四個欄位都收到中文，其他檢查也通過。 |
| FAILED | 1 | 程式或檢查出錯，或對照框成功但程式未能組字。 |
| INCONCLUSIVE | 3 | 對照框不能組字，無從判定程式是否可用。停止本次驗收。 |

主程式的結果不涵蓋遠端畫面內的候選字、倉頡、速成或實體鍵盤。

## 檢查版與正式版

從同一份原始碼執行 [Windows build](../../.github/workflows/windows.yml)，使用相同的 SDK、鎖定套件、Native AOT 發佈與打包步驟，兩版的中間檔與成品分開存放。

| 成品 | 驗收範圍 |
|---|---|
| `FastRemote-trial` 檢查版 | 僅 `-p:FastRemoteChecks=true` 編入自我測試。保留全部原有檢查，含輸入法、SSH 與後續低權限登入。 |
| `FastRemote-release` 正式版候選 | 預設建置。打包後實際開關主視窗、驗證 RDP 子程序在低完整性與獨立容器內回應。另用測試機的臨時帳號，檢查正常登入、斷線和密碼錯誤只嘗試一次。 |

[正式版檢查](../../tests/FastRemote.WindowsCheck/ReleaseCheck.cs)同時掃描兩份執行檔的 UTF-8 與 UTF-16 字串。檢查版必須找得到 `--selftest` 與 `--for-tests`，正式版必須找不到。正式版只接受一般啟動及單一的 `--rdp-session` 子程序參數。傳入測試參數須以代碼 2 結束，不得建立測試目錄。

[配對紀錄](../../tests/FastRemote.WindowsCheck/ReleasePair.cs)包含提交、Windows 執行編號及兩份套件中每個檔案的 SHA-256。測試前記錄、上傳前重算，[低權限檢查](../../.github/workflows/low-sign-in.yml)下載後再核對。核對失敗就停止。發佈前仍須依 [AGENTS.md](../../AGENTS.md) 完成驗收與審查。

**限制**　Windows 不接受低完整性程序登入同一台電腦，故正式版的本機登入以一般完整性測試。這項結果和容器啟動的結果分開記錄。檢查版如須改動協商設定才登入，也不能代替原設定下由正式版低完整性容器登入另一台 Windows 的驗證。

## 2026-12-30 驗收紀錄

提交 [`81d7b65`](https://github.com/cct08311github/fast-remote/commit/81d7b65694ced49b0b7147b91c9c684cdc1e00f8) 先跑 [Windows 與 SSH](https://github.com/cct08311github/fast-remote/actions/runs/52678304461)，再跑[低權限登入](https://github.com/cct08311github/fast-remote/actions/runs/52681600381)。兩個工作流程都成功。下載後核對兩個 ZIP 的 SHA-256 與 GitHub 紀錄相符，套件內 30 個檔案也都符合 `pair.sha256`。下表是各自的執行檔雜湊，僅供核對這次建置。

| 套件 | `FastRemote.exe` SHA-256 |
|---|---|
| 正式版候選 | `99A9D4C84D7C33C492DC1E560F0BD9A3552C4DA94984EF8FAF1952C88470CA7A` |
| 檢查版 | `6739477B994CA0294AA0856EB41198A9012F6A233D543BD41264CBF98052B109` |

- 正式版候選通過主視窗開關、拒絕 8 組測試參數、執行檔旗標檢查及獨立容器內低完整性回應。另在一般完整性下驗證本機登入和斷線，密碼錯誤時只嘗試一次。
- 檢查版通過切換頁籤後返回、搜尋時的焦點與提示操作。IME 對照組未能組字，中文輸入無法判定。多螢幕、負座標與混合縮放未驗證。
- 低權限流程核對了同一次建置的兩份套件。測試伺服器無法用原設定建立工作階段，登入成功的是另外建置、調整協商設定的檢查版。正式版用原設定從低完整性容器登入另一台 Windows 仍未驗證。

## 2026-12-30 整合驗收

[`858ae84` 的 Windows 建置](https://github.com/cct08311github/fast-remote/actions/runs/52693646027)在 GitHub 代管環境通過 1,629 項產品測試、37 項共用日誌測試與 Linux 上的 SSH 檢查。鍵盤切換 200 次，焦點都在預期視窗。多螢幕、負座標和混合縮放未驗證。

兩份 ZIP 與 GitHub 的 SHA-256 相符，解開後共 30 個檔案符合本次 `pair.sha256`。正式版候選通過主視窗開關、拒絕測試指令、低完整性容器回應，以及一般完整性下的登入、斷線與密碼錯誤時只送出一次的檢查。執行檔 SHA-256 如下。

| 套件 | `FastRemote.exe` SHA-256 |
|---|---|
| 正式版候選 | `E4F8260307A3BCB6AB40F7B4D1B7533ECF6A81035DFC86282BBD0502BF72FF0C` |
| 檢查版 | `F9929FC2F8E99604BA03372D085E6DCB0F6D720E4ACF86AA0AB89E05E565D9EF` |

同一提交的 `ime` 在 windows-2025 上確認繁體中文基本功能已安裝。`ime-results/facts.txt` 顯示 Windows 對照框第一次收到「中文」（U+4E2D U+6587），名稱、備註、搜尋與終端均為 `ok`。主程式與連線程序的延伸功能原則分別為 0 和 1，結論為 `PASSED`。

同版[低權限登入](https://github.com/cct08311github/fast-remote/actions/runs/52698252798)核對了建置 52693646027 和兩份執行檔。測試伺服器仍須用調整協商設定的檢查版才能建立工作階段。該版由一般使用者啟動也通過，50 次切換沒有把鍵盤交給錯誤的視窗。正式版原設定的低權限跨機登入未驗證。
