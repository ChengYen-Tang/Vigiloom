# 管理套件與批量更新 Agent

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/agent-updates.md)

以管理員開啟 **平台管理 → Agent 套件與更新**。若已在 **設備與主機 → 安裝 Agent**，可直接切換到相同的 **套件庫**、**主機與更新** 或 **更新紀錄** 頁籤。

<a id="packages"></a>

## 將套件下載至平台

1. 在 **套件庫** 選 **同步 GitHub 發布版本**。同步只取得版本清單。
2. 展開版本，依目標主機的作業系統、架構與 CPU 相容性選 **下載至平台**。若有多種主機，請為同一版本下載各自需要的套件。
3. 在該列查看連線、下載及驗證進度。更新包與安裝包分別顯示進度。等到 **已下載** 再回到套件庫。

若顯示 **更新包已下載，安裝包未取得**，已有 Agent 的主機可以使用更新包。要[在新主機安裝](agent.md)，請按 **重試** 取得安裝包。若顯示 **未確認下載完成**，先重新開啟套件庫核對下載狀態，再重試缺少的套件。

下載 Windows 安裝包時，Resources 會預先從 GitHub 及 Microsoft 下載相依工具，存到平台套件目錄的 `dependencies` 子目錄。安裝包與工具分開快取。若預先下載失敗，主機需要該工具時 Resources 會重試。請允許 Resources 存取 GitHub 發布檔案、`download.sysinternals.com`、`aka.ms` 及其下載重新導向目的地。多個 Resources 實例請共用套件目錄。

<a id="installers"></a>

## 從 GitHub 選擇安裝包

前往 [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases)，開啟所需版本的 `agent-v` 發行項目，依目標主機選一個安裝包即可。平台會從同一份安裝包取出更新包，供已安裝 Agent 的主機使用。

主機或虛擬機器支援 SSE3、SSSE3、SSE4.1、SSE4.2、POPCNT 和 CX16 時，請選 **標準版**。缺少其中一項時，請選 **舊版 CPU 相容版**。

| 目標主機 | 標準版 | 舊版 CPU 相容版 |
| --- | --- | --- |
| Windows x64 | `vigiloom-agent-win-x64.zip` | `vigiloom-agent-win-x64-compat.zip` |
| Windows x86 | `vigiloom-agent-win-x86.zip` | `vigiloom-agent-win-x86-compat.zip` |
| Linux x64 | `vigiloom-agent-linux-x64.tar.gz` | `vigiloom-agent-linux-x64-compat.tar.gz` |

`linux-tools-source.tar.gz` 是隨附的 Linux 工具原始碼，安裝與更新時都可略過。

## 選擇要更新的主機

1. 在套件庫找到目標版本，按 **選擇主機**。也可直接開啟 **主機與更新**，稍後再選 **目標版本**。
2. 先用名稱或 IP、群組、作業系統、目前版本或連線狀態篩選。變更篩選會清除勾選。
3. 逐台勾選，或勾 **本頁**。翻頁會保留選擇。結果有多頁時，按 **全選符合條件的主機** 可跨頁選取。
4. 核對目標版本，按 **檢查更新**。此時可以 **返回選擇** 調整清單。

![確認更新畫面中選了三台主機，其中一台沒有相容套件，另外兩台配對到 win-x64](../images/agent-update.jpg)

上例選了 3 台，Host 1 沒有相容套件，所以按 **確認更新 2 台** 只會指派給 Host 0 和 Host 2。若要涵蓋 Host 1，先下載相容套件，再重新檢查。其他略過原因包括已是目標版本、已指派該版本或尚未回報架構。

## 確認更新結果

送出後先核對已指派與未指派的台數，再到 **更新紀錄** 查看每台主機的結果。**已指派** 表示平台已記錄目標版本。等主機回報後，確認目前版本符合目標且心跳持續更新。

- **等待回報**　回到 **主機與更新** 核對連線狀態和最後心跳時間。
- **未指派，請重新確認**　重新整理並核對該主機的目前版本及指派版本，再決定是否重新指派。
- **更新失敗**　點選主機名稱，在 [Agent 頁籤](agent-settings.md) 查看原因，由管理員決定是否手動回滾。

---

[安裝 Agent](agent.md) · [調整單台主機的採集設定與版本](agent-settings.md)
