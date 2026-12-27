# 每條 RDP 連線一個 AppContainer（設計，1.0 項目 C）

狀態：設計已採用，依下方步驟實作中。Refs #10、#23。「文件」指 Microsoft 文件，「實測」指 `experiments/` 的結果，「未量」是還沒在 Windows 確認。

## 目標與固定條件

讓每條連線和其他連線分開。這不代表「沙箱」或「已隔離」，說明文字不可這樣寫。
- 每條連線一個新容器，名稱隨機，不共用。能力只給 `internetClient`、`privateNetworkClientServer`。
- 低完整性、Job、受保護資料夾、鍵盤保護照舊；`AuthenticationLevel` 維持 2。
- 沒有關閉的設定。建不了容器或讀不到程式檔就不連線，告訴使用者原因和做法，不退回只有低完整性。

## 啟動順序

1. 主程式核對憑證（現有流程）。
2. 確認程式檔有容器需要的讀取項目，沒有就加上並讀回。
3. 記下容器名稱，`CreateAppContainerProfile`。
4. 寫 `CertHash`，給這個容器讀那一個機碼的權限。
5. 暫停狀態建立程序（現有權杖＋`SECURITY_CAPABILITIES`＋控制代碼清單），放進 Job 後才繼續。
6. 連線程序在 `Connect` 前自己讀一次 `CertHash`，和主程式給的指紋相同才連。讀不到或不同就停。
7. 登入完成或程序結束後收回機碼權限；程序結束後刪容器設定檔和紀錄。

## 程式檔的讀取權

容器能做的事是使用者權限和容器權限的交集，程式檔要另有給容器的讀取與執行項目。清單等資料在 `%LOCALAPPDATA%\FastRemote`，不在程式資料夾。

| 做法 | 啟動時間 | 清理 | 網路磁碟、FAT、不能改權限 | 其他容器讀得到 |
|---|---|---|---|---|
| A. 給所有應用程式套件（`S-1-15-2-1`），只加在程式自己的檔案 | 加一次，之後只檢查 | 不必每次清 | 加不了就拒絕連線 | 本程式的公開檔案 |
| B. 每條連線加自己的容器 SID，用完收回 | 每次改兩次權限 | 當掉會留下項目，多條要排隊改 | 同 A | 別的容器讀不到 |
| C. 複製到本機自己的資料夾再執行 | 每版複製一次，每次要核對雜湊 | 要清舊版 | 來源唯讀也可用 | 同 A 或 B |

**建議 A。** 檔案本來就公開，沒有秘密；沒有殘留要清；不必複製會執行的檔案。
- 逐一加在 exe 和隨附的 DLL，**不**在資料夾上設可繼承的項目：使用者可能解壓縮在下載資料夾或桌面，繼承會連其他檔案一起開放。
- 不需要 `S-1-15-2-2`（那是給限制更多的 LPAC）。`Program Files` 通常已有（SQL Server 文件，一般情況未量）。
- 失敗訊息：「無法讓連線部分讀取程式檔。請把整個資料夾移到這台電腦的磁碟（例如使用者資料夾下）後再開啟。」
- 網路磁碟：容器可能讀不到。FAT 沒有存取清單。兩者行為都未量。
- 另一個較窄的做法：用自訂能力 SID（`DeriveCapabilitySidsFromName`）取代 A 的對象。它是第三個能力，和「只給兩個能力」不合，沒有採用。

## 憑證：`CertHash`

元件只能接受主程式核准的那張憑證。
- 容器裡的 `HKEY_CURRENT_USER` 能讀到什麼，文件沒有寫清楚。文件只說容器有自己的虛擬登錄區，不可假設讀得到使用者的機碼。**未量。**
- 做法：主程式在 `...\Terminal Server Client\Servers\<主機>` 寫入後，只對這個機碼加「這個容器 SID：讀取」，之後只收回自己加的那一項。永遠不給寫入。改存取清單時用具名鎖排隊。
- 第 6 步的自我核對讓「讀不到」停在送出密碼之前。它不能證明元件用同一條路讀取，所以一定要在 Windows 量反例：指紋不符時，元件不接受。
- 同一主機名稱的兩個連接埠共用一個值（現有限制）。量出來元件讀不到時，不放寬驗證層級；這項停住，重新設計。

## 容器的生命週期

- 名稱 `fastremote.conn.<32 個十六進位字>`（規定上限 64 字）。
- 建立前先在 `%LOCALAPPDATA%\FastRemote\containers\<名稱>` 留紀錄，主程式持有該檔的獨占鎖。
- 程序結束後 `DeleteAppContainerProfile`；先關掉相關控制代碼。失敗就保留紀錄，下次再刪。
- 啟動後在背景清理：鎖得到的紀錄就是沒有主人的，刪設定檔、收回機碼權限、刪紀錄。不擋視窗出現。
- 只刪自己紀錄裡、名稱格式相符的。

## 本機位址（loopback）

容器預設連不到 `127.0.0.1`／`::1`，加能力也一樣（文件）。`CheckNetIsolation` 的例外是偵錯設定，產品不設定、也沒有設定它的程式路徑。

現在經本機通道（例如 SSH 轉接埠）的連線可以用，改用容器後會失效。選項：

| 選項 | 安全代價 |
|---|---|
| 1. 不支援，告訴使用者「連線部分連不到這台電腦上的位址，請直接填主機位址」 | 無；失去通道用法 |
| 2. 主程式連到通道，經控制代碼把位元組交給容器內的本機監聽，元件連容器內位址 | 多一段主程式轉送（內容仍是 TLS 加密）；不需例外。同一容器內本機可通（實測），整個登入未量；`CertHash` 改記在容器內位址名下；Kerberos 不能用 |
| 3. 本機位址的連線不用容器 | 這類連線沒有分開，等於有退路，和固定條件衝突 |
| 4. 通道改聽區域網路位址 | 通道會對網路開放，不建議 |

建議：先做 1 的訊息，1.0 出版前做 2 並量測；2 做不成再由所有者在 1 和 3 之間決定。

## Windows 檢查怎麼辦

- 容器一定是低完整性，而低完整性本來就不能登入同一台 Windows（現有訊息 2308/7）。本機例外解不了這點；那些自我測試照舊用 `SignsInHere`（中完整性、無容器），不算容器的證據。
- 對 WSL 伺服器的登入：優先讓 `target.test` 指到 WSL 的位址而不是 127.0.0.1（實驗用過，不需例外）。
- 測試監聽一定要在本機時（例如轉送、沉默主機）：容器名稱固定為 `fastremote.test.loopback.1` 到 `.8`，只有 `Program.IsSelfTest` 能選。提升權限的檢查程式在開始時先刪舊例外、用 `CheckNetIsolation LoopbackExempt -a -n=<名稱>` 加上，`finally` 裡用 `-d` 刪掉。產品名稱前綴不同，例外套不到產品連線。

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

## Windows 上要量的項目

1. 程序確實在容器裡、低完整性、能力只有兩個、特權沒有增加、Job 仍在。
2. 只在檔案上加讀取項目能否啟動；沒有項目時得到什麼錯誤；下載資料夾、網路磁碟、FAT。
3. `CertHash`：加權限前後能否讀到；指紋相符時登入，不符時不接受。
4. 私有位址、真正的 DNS 名稱與短名稱；本機位址如預期失敗；轉送做法。
5. 網域帳號（不加 `enterpriseAuthentication`）。文件說它是給使用登入者 Windows 身分的程式；本程式明確給帳密，推測不需要。
6. 上表其他功能、時間、清理（強制結束主程式後再啟動）、以系統管理員啟動。

掛鉤、監看按鍵、合成輸入、其他程序讀剪貼簿：**維持「未量測」**，不寫測試，不換說法重試。
## 實作步驟（每步一個提交）

| 步 | 檔案 | Mac 單元測試能證明 |
|---|---|---|
| 1 名稱、紀錄、清理規則 | `FastRemote.Core/Containers.cs`、測試 | 名稱格式、不重複、測試名稱限制、哪些紀錄可清 |
| 2 建立與刪除設定檔、能力 | `FastRemote.Rdp/AppContainer.cs`、`ConnectionProcess.cs` | 能力清單只有兩個（其餘需 Windows） |
| 3 程式檔讀取項目與拒絕訊息 | `FastRemote.Rdp/ProgramAccess.cs`、`FastRemote.Core` 訊息 | 要加哪些檔、各種失敗的文字 |
| 4 `CertHash` 權限與自我核對 | `ControlRecord.cs`、`RdpTab.cs`、`Protocol.cs`、`SessionHost.cs` | 指紋比對、命令欄位、只收回自己加的項目的規則 |
| 5 接到連線流程，背景清理 | `RdpProcess.cs`、`HostBook.cs`、`Program.cs` | 順序與失敗時不啟動（以假介面） |
| 6 本機位址訊息，再做轉送 | `RdpReasons.cs`、`ThisComputer.cs` | 哪些位址走哪條路 |
| 7 Windows 檢查與說明 | `tests/FastRemote.WindowsCheck`、`tools/`、`docs/` | 無 |

## 文件

- [啟動 AppContainer](https://learn.microsoft.com/windows/win32/secauthz/implementing-an-appcontainer)
- [CreateAppContainerProfile](https://learn.microsoft.com/windows/win32/api/userenv/nf-userenv-createappcontainerprofile)、[DeleteAppContainerProfile](https://learn.microsoft.com/windows/win32/api/userenv/nf-userenv-deleteappcontainerprofile)
- [虛擬檔案與登錄區](https://learn.microsoft.com/windows/win32/secauthz/appcontainer-for-legacy-applications-)、[網路能力](https://learn.microsoft.com/windows/apps/develop/networking/networking-basics)、[loopback](https://learn.microsoft.com/windows/apps/develop/communication/interprocess-communication#loopback)
- [機碼存取權](https://learn.microsoft.com/windows/win32/sysinfo/registry-key-security-and-access-rights)
- [給資料夾讀取權的例子](https://learn.microsoft.com/sql/machine-learning/install/custom-runtime-r)、[CheckNetIsolation 例外](https://learn.microsoft.com/windows/msix/app-installer/web-install-iis)
