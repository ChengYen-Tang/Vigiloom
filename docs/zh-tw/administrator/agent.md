# 安裝 Agent 監控主機

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/agent.md)

直接前往 **設備與主機 → 安裝 Agent**。安裝程式會向平台註冊主機，無須先新增 Ping 設備或手動填設備 ID。

## 準備套件

若 **安裝** 頁已有需要的版本，可直接下載。若沒有，切到 **套件庫 → 同步 GitHub 發布版本**，找到對應版本和作業系統，選擇 **下載至平台**。同步只取得發布清單，下載後才有可供安裝的套件。

回到 **安裝**，依目標主機選擇平台、架構、CPU 相容性與版本。按 **選擇套件** 後下載。較舊的處理器可展開 **如何選擇 CPU 版本？**。圖中的版本僅是範例，Agent 和 Server 各自發布。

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

## 檢查回報

切到 **Agent 狀態 → 最近回報的主機**，確認主機名稱與回報時間。回到 **設備與主機** 找到主機，從 **編輯** 加入群組，再按 **查看** 檢查效能與日誌。

![主機 Agent 頁籤並列目前版本、指派版本與上次套用設定的時間](../images/agent-status.jpg)

- 找不到主機時，在目標電腦確認 Gateway 網址可達、安裝已完成且 Agent 服務正在執行。
- 心跳正常但某類資料為空時，先核對主機採集設定、日誌來源和時間範圍。全平台預設值在 **平台管理 → Agent 全域設定**。

<a id="uninstall"></a>

## 移除本機 Agent

若要移除本機程式，先看安裝頁的 **移除指引**。一般移除保留本機資料，完整清除才加上 Windows 的 `-Purge` 或 Linux 的 `--purge`。移除本機 Agent 不會刪除平台上的設備與歷史。

---

[檢查主機效能與日誌](hosts.md) · [調整採集設定與更新 Agent](agent-settings.md)
