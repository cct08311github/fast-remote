# 每條 RDP 連線一個 AppContainer（設計，1.0 項目 C）

狀態：設計已採用，依下方步驟實作中。Refs #10、#23。「文件」指 Microsoft 文件，「實測」指 `experiments/` 的結果，「未量」是還沒在 Windows 確認。

## 目標與固定條件

讓每條連線和其他連線分開。這不代表「沙箱」或「已隔離」，說明文字不可這樣寫。
- 每條連線一個新容器，名稱隨機，不共用。能力只給 `internetClient`、`privateNetworkClientServer`。
- 低完整性、Job、受保護資料夾、鍵盤保護照舊；`AuthenticationLevel` 維持 2。
- 沒有關閉的設定。建不了容器或讀不到程式檔就不連線，告訴使用者原因和做法，不退回只有低完整性。

## 啟動順序

1. 主程式核對憑證（現有流程）。
2. 記下容器名稱，`CreateAppContainerProfile`。
3. 寫 `CertHash`，給這個容器讀那一個機碼的權限，並讀回。
4. 暫停狀態建立程序（現有權杖＋`SECURITY_CAPABILITIES`＋控制代碼清單），放進 Job，讀回權杖，相符才繼續。
5. 連線程序在 `Connect` 前自己讀一次 `CertHash`，和主程式給的指紋相同才連。讀不到或不同就停，不把密碼交給元件。
6. 程序結束後收回機碼權限，再刪容器設定檔和紀錄。

## 程式檔的讀取權：不用加

2026-12-27 在 Windows Server 2025（10.0.26100）實測，run 52097180239，使用者資料夾和下載資料夾各一次：

- 沒有任何給應用程式套件的項目時，連線程序在新的容器裡照樣啟動並建立元件。推論：執行檔由主程式開啟，連線程序也用不到旁邊的 DLL。
- 同一個容器讀不到程式檔、探測程式自己的檔案、旁邊的 3 個 DLL 和無關的檔案；容器外的對照組都讀得到。

所以產品不改任何程式檔或資料夾的權限。原先比較過的三種加權限做法都不需要。以後連線程序若要載入隨附的檔案，這個前提就不成立，要重新量。

## 憑證：`CertHash`

元件只能接受主程式核准的那張憑證。
- 同一次實測：沒有項目時讀寫都被拒絕；加上「這個容器 SID：讀取」後讀得到、寫不進去；另一個容器仍讀不到；收回後又讀不到，其他項目不變。元件自己在容器裡也讀得到：有紀錄時不再警告，沒有紀錄時會警告（run 52100874462）。
- 做法：主程式在 `...\Terminal Server Client\Servers\<主機>` 寫入後，只對這個機碼加「這個容器 SID：讀取」，之後只收回自己加的那一項。永遠不給寫入。改存取清單時在主程式內排隊；同時只有一個主程式在使用清單。
- 第 6 步的自我核對讓「讀不到」停在送出密碼之前。它不能證明元件用同一條路讀取，所以一定要在 Windows 量反例：指紋不符時，元件不接受。
- 同一主機名稱的兩個連接埠共用一個值（現有限制）。量出來元件讀不到時，不放寬驗證層級、不讓容器可寫、不關掉憑證警告；這項停住，重新設計。

## 容器的生命週期

- 名稱 `fastremote.conn.<32 個十六進位字>`（規定上限 64 字）。
- 建立前先在 `%LOCALAPPDATA%\FastRemote\containers\<名稱>` 留紀錄，主程式持有該檔的獨占鎖。
- 程序結束後 `DeleteAppContainerProfile`；先關掉相關控制代碼。失敗就保留紀錄，下次再刪。
- 啟動後在背景清理：鎖得到的紀錄就是沒有主人的，刪設定檔、收回機碼權限、刪紀錄。不擋視窗出現。
- 只刪自己紀錄裡、名稱格式相符的。

## 本機位址（loopback）

容器預設連不到 `127.0.0.1`／`::1`，加能力也一樣（文件）。`CheckNetIsolation` 的例外是偵錯設定，產品不設定、也沒有設定它的程式路徑。

**已定案：1.0 不支援連到本機位址，也不做轉送。** 經其他程式在本機轉接的連線（例如 SSH 轉接埠）因此不能用。

- 連線前就說明「連線部分連不到這台電腦上的位址，請改填主機本身的位址」，不啟動連線程序，也不送出密碼。
- 清單裡這類主機的資料照樣保留，不刪除、不改寫。
- 寫進 1.0 的限制說明。
- 不採用：由主程式轉送（憑證核對會失去意義）、本機位址不用容器（等於有退路）、通道改聽區域網路位址（會對網路開放）。

## Windows 檢查怎麼辦

- 容器一定是低完整性，而低完整性本來就不能登入同一台 Windows（現有訊息 2308/7）。本機例外解不了這點；那些自我測試照舊用 `SignsInHere`（中完整性、無容器），不算容器的證據。
- 對 WSL 伺服器的登入：優先讓 `target.test` 指到 WSL 的位址而不是 127.0.0.1（實驗用過，不需例外）。
- 測試監聽一定要在本機時（例如沉默主機）：容器名稱固定為 `fastremote.test.loopback.1` 到 `.8`，只有 `Program.IsSelfTest` 能選。提升權限的檢查程式在開始時先刪舊例外、用 `CheckNetIsolation LoopbackExempt -a -p=<SID>` 加上，`finally` 裡用 `-d` 刪掉。產品名稱前綴不同，例外套不到產品連線。

## 其他功能

| 項目 | 現在知道的 | 處理 |
|---|---|---|
| 嵌入、鍵盤交接、改變大小、登入、畫面、按鍵 | 實測通過 | 併入正式檢查 |
| 輸入法與文字輸入 | 未量 | 跑現有 `ime` 檢查，另由人打中文確認 |
| 剪貼簿複製貼上 | 未量 | 由人確認；不寫由其他程序讀剪貼簿的測試 |
| 印表機、智慧卡、序列埠、音訊 | 未量 | 由人確認；不能用的項目要明說，不可默默失效 |
| 憑證與帳密對話框 | 未量 | 量是否出現、可回答、位置正確 |
| DPI 與縮放 | 未量 | 100%、150%、跨螢幕各看一次 |
| 同時多條、重新連線 | 未量 | 4 條同時、連續重連 10 次，設定檔不增加 |

**連線時間上限（建議）：** 從按下連線到 `ready`，中位數增加不超過 200 毫秒，20 次中最慢不超過 1 秒。同一台、同一版本，有無容器交替各 20 次；「無容器」只有自我測試能開。

這個上限**尚未量測**：還沒有做有無容器的對照。Windows 檢查現在只量「建立容器（含讀取項目）的時間」，數字由產品自己回報，不含從按下連線到 `ready` 的其他部分。

## Windows 上要量的項目

1. 程序確實在容器裡、低完整性、能力只有兩個、特權沒有增加、Job 仍在。
2. （已量）沒有讀取項目也能啟動。未量：從網路磁碟、FAT 執行。
3. `CertHash`：加權限前後能否讀到（已量）；元件在有紀錄時不警告、沒有時警告（已量）。用 run-low-sign-in 真正登入時，元件在容器裡讀到紀錄，`CertHash` 等於伺服器憑證的 SHA-256（由外部比對），沒有停留的警告，也沒有人點任何東西；這是改了 `PutNegotiateSecurity` 的版本。一般使用者、產品自己的容器名稱、沒有本機例外、直接連到 WSL 位址，也登入成功。原版登入另一台真實主機未量。
4. 私有位址、真正的 DNS 名稱與短名稱；本機位址如預期失敗。
5. 網域帳號（不加 `enterpriseAuthentication`）。文件說它是給使用登入者 Windows 身分的程式；本程式明確給帳密，推測不需要。
6. 上表其他功能、時間、清理（強制結束主程式後再啟動）、以系統管理員啟動。

掛鉤、監看按鍵、合成輸入、其他程序讀剪貼簿：**維持「未量測」**，不寫測試，不換說法重試。
## 實作步驟（每步一個提交）

| 步 | 檔案 | Mac 單元測試能證明 |
|---|---|---|
| 1 名稱、紀錄、清理規則 | `FastRemote.Core/Containers.cs`、測試 | 名稱格式、不重複、測試名稱限制、哪些紀錄可清 |
| 2 建立與刪除設定檔、能力 | `FastRemote.Rdp/AppContainer.cs`、`ConnectionProcess.cs` | 能力清單只有兩個（其餘需 Windows） |
| 3 程式檔讀取項目 | 取消，實測不需要 | 無 |
| 4 `CertHash` 權限與自我核對 | `ControlRecord.cs`、`RdpTab.cs`、`Protocol.cs`、`SessionHost.cs` | 指紋比對、命令欄位、只收回自己加的項目的規則 |
| 5 接到連線流程，背景清理 | `RdpProcess.cs`、`HostBook.cs`、`Program.cs` | 順序與失敗時不啟動（以假介面） |
| 6 本機位址的說明 | `RdpTab.cs`、`FastRemote.Core` 的規則 | 哪些位址算本機 |
| 7 Windows 檢查與說明 | `tests/FastRemote.WindowsCheck`、`tools/`、`docs/` | 無 |

## 文件

- [啟動 AppContainer](https://learn.microsoft.com/windows/win32/secauthz/implementing-an-appcontainer)
- [CreateAppContainerProfile](https://learn.microsoft.com/windows/win32/api/userenv/nf-userenv-createappcontainerprofile)、[DeleteAppContainerProfile](https://learn.microsoft.com/windows/win32/api/userenv/nf-userenv-deleteappcontainerprofile)
- [虛擬檔案與登錄區](https://learn.microsoft.com/windows/win32/secauthz/appcontainer-for-legacy-applications-)、[網路能力](https://learn.microsoft.com/windows/apps/develop/networking/networking-basics)、[loopback](https://learn.microsoft.com/windows/apps/develop/communication/interprocess-communication#loopback)
- [機碼存取權](https://learn.microsoft.com/windows/win32/sysinfo/registry-key-security-and-access-rights)
- [給資料夾讀取權的例子](https://learn.microsoft.com/sql/machine-learning/install/custom-runtime-r)、[CheckNetIsolation 例外](https://learn.microsoft.com/windows/msix/app-installer/web-install-iis)
