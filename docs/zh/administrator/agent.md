# 安裝 Agent 監控主機

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/agent.md)

直接前往 **設備與主機 → 安裝 Agent**。安裝程式會向平台註冊主機，無須先新增 Ping 設備或手動填設備 ID。

## 主機不能連外時

受監控主機只需能連到 Vigiloom Gateway。請先更新平台的 Gateway 和 Resources，再從套件庫取得新版安裝包。

- **Windows** 安裝程式先驗證管理員身分，再透過 Gateway 取得所需的 YARA、Sysmon 和 Visual C++ 執行階段。工具準備完成後才建立設備。若下載失敗，請檢查 Resources 的連外權限與日誌，修正後重新執行安裝。
- **Linux x64** 安裝包和更新包隨附 ICU、YARA 與 `ss`，不會在主機上執行套件管理器。主機仍須具備 systemd、glibc 和 .NET 所需的基本系統函式庫。

## 準備套件

若 **安裝** 頁沒有需要的版本，先到 **平台管理 → Agent 套件與更新 → 套件庫**，再[下載對應套件](agent-updates.md#packages)。若從 GitHub 直接下載，請[依作業系統和 CPU 選擇安裝包](agent-updates.md#installers)。

回到 **安裝**，依目標主機選擇平台、架構、CPU 相容性與版本。按 **選擇套件**。若看到 **將安裝包下載至平台**，先按下並等候完成，再按 **下載** 將檔案存到目標電腦。較舊的處理器可展開 **如何選擇 CPU 版本？**。圖中的版本僅是範例，Agent 和 Server 各自發布。

![安裝 Agent 頁面，左側選擇系統與版本，右側可複製該平台的安裝指令](../images/agent-install.jpg)

## 在目標主機執行

將套件解壓縮，在解壓目錄開啟終端機，使用頁面上的 **複製安裝指令**。Windows 請以系統管理員身分開啟 PowerShell。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

Linux 使用具備 sudo 權限的帳號。

```bash
sudo bash ./install.sh
```

依提示輸入 **目標主機可連線的 Gateway 網址** 和 Vigiloom 管理員帳密。例如平台在另一台主機時，請填該主機的網址，`localhost` 會指向正在安裝 Agent 的電腦。

### Gateway 憑證檢查

Agent 和 Updater 預設略過 Gateway 的 HTTPS 憑證檢查，首次註冊、資料回報、長連線與下載更新都適用。HTTPS 仍會加密，但無法確認對方身分，冒充平台者可能取得管理員帳密或干預更新。

若要驗證平台身分，請使用 HTTPS 與主機信任且名稱相符的憑證。在 Windows 安裝指令末尾加上 `-VerifyCertificate`，Linux 則加上 `--verify-certificate`。已安裝的主機可在兩個服務各自的環境設定中加入 `VIGILOOM_AGENT_VERIFY_CERTIFICATE=true`，再重新啟動兩個服務。

## 檢查回報

在 Active Directory 網域控制站上，Agent 透過同機的 Vigiloom Updater 讀取各核心 CPU 使用率與磁碟 I/O。安裝、升級和移除都不會調整網域群組成員。如果只有這兩類資料缺漏，請確認 Updater 已更新並正在執行，等兩次採樣後再查看。

切到 **主機與更新**，用主機名稱或 IP 搜尋，核對連線狀態、心跳時間及目前版本。點選主機名稱可查看該主機的 **Agent** 頁籤。回到 **設備與主機** 找到主機，從 **編輯** 加入群組，再按 **查看** 檢查效能與日誌。

![主機 Agent 頁籤並列目前版本、指派版本與上次套用設定的時間](../images/agent-status.jpg)

- 找不到主機時，在目標電腦確認 Gateway 網址可達、安裝已完成且 Agent 服務正在執行。
- 心跳正常但某類資料為空時，先核對主機採集設定、日誌來源和時間範圍。全平台預設值在 **平台管理 → Agent 全域設定**。

## Agent 心跳中斷時

開啟 **設備與主機 → 選擇主機 → Agent → 故障診斷**。先比對三個時間。Ping 由平台量測，心跳由 Agent 發送，服務狀態則由獨立的 Updater 觀測。Updater 回報不會更新 Agent 的最後心跳。

| 觀測結果 | 建議處理 |
| --- | --- |
| Ping 可達、心跳中斷，Updater 顯示服務異常結束 | 查看故障次數與同類故障主機數。若自動重啟已暫停，先下載診斷檔，再決定是否手動重啟。 |
| 服務已停止 | 確認是否有人手動停止服務。正常停止不會觸發自動復原。 |
| 無回應 | Updater 仍看得到程序，但該程序先前正常的本機心跳和平台心跳都已逾時。系統會嘗試收集診斷，不會僅憑這兩項訊號自動重啟。 |
| 平台通訊異常 | 檢查 Gateway、網路與註冊狀態。通訊失敗本身不會觸發重啟。 |
| 沒有回報、回報超過 3 分鐘或資料不足 | 檢查 Updater 版本、服務和網路。舊版不一定支援診斷，僅憑過期的本機心跳檔無法判定 Agent 當機。 |

Updater 約每 10 秒檢查服務，每分鐘獨立回報。如果確認服務異常結束或心跳工作持續停滯，首次可立即復原，後續等待 30 秒、2 分鐘。10 分鐘內最多嘗試 3 次。再次故障時會暫停自動重啟，連續正常 30 分鐘後重置。維護、升級期間和由作業系統負責復原時，Updater 會避免重複操作。

管理員可按 **收集診斷**，待 Updater 收到命令並完成後續 1 分鐘觀測，再重新整理查看紀錄。**重啟 Agent** 需要再次確認，會短暫中斷採集。命令等候 10 分鐘後失效。手動要求和下載均有操作稽核。請將下載的 `.json.gz` 視為內部資料，解壓縮後再檢查，分享前確認已移除敏感資訊。

Agent 的本機 JSONL 日誌每檔最多 5 MB、共 4 檔，保留最近 3 個 UTC 日曆日。平時只回報狀態。發生故障時會擷取前 5 分鐘和後 1 分鐘內能取得的服務狀態、資源用量和日誌。重複故障累計次數，離線時最多暫存 3 包自動樣本及 1 包手動樣本，最多保留 16 筆摘要。若 Updater 也無法連線，平台需要等到恢復通訊後才能收到紀錄。

## 變更已安裝 Agent 的伺服器網址

同一套 Vigiloom 更換 IP、網域或連接埠時，在目標主機解壓對應平台及 CPU 的新版安裝包。從解壓目錄執行下列指令，不必尋找安裝位置或重新註冊。即使舊網址已離線、主機仍安裝 1.0.3，也可以使用含換址腳本的完整新版安裝包。

**Windows**（以系統管理員身分開啟 PowerShell）

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\change-server.ps1
```

**Linux**

```bash
sudo bash ./change-server.sh
```

腳本會顯示目前網址並詢問新網址。批次部署時，可在 Windows 指令後加上 `-Server https://monitor.example.com:7043/`，Linux 則加上 `--server https://monitor.example.com:7043/`。

請先確認新網址可信。腳本沿用原本的憑證驗證設定，會使用現有 Agent 憑證向新網址核對 Agent ID 和設備 ID。執行時會停止 Agent 和 Updater，更新兩者的連線設定後重新啟動。核對身分與變更綁定共用 4 分鐘的期限，Windows 腳本最多等待每次維護操作 5 分鐘。核對失敗時保留原設定，啟動失敗時嘗試還原。設備歷史與待送資料都會保留。

完成後在 **主機與更新** 確認原主機的心跳時間持續更新。若要改連另一套獨立平台，需另外註冊。

<a id="uninstall"></a>

## 移除本機 Agent

若要移除本機程式，先看安裝頁的 **移除指引**。一般移除保留本機資料，完整清除才加上 Windows 的 `-Purge` 或 Linux 的 `--purge`。移除本機 Agent 不會刪除平台上的設備與歷史。

---

[檢查主機效能與日誌](hosts.md) · [調整採集設定與更新 Agent](agent-settings.md)
