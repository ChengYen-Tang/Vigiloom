# 透過 MCP 連接 AI 用戶端

[管理員操作手冊](README.md) · [部署方式](../installation/mcp.md) · [English](../../en/administrator/mcp.md)

1. 開啟右上角使用者選單，選擇 **個人存取權杖 → 建立 PAT**。填入名稱與有效天數（預設 30 天，可填 1～365 天，填 `0` 表示永不到期），勾選 **MCP**。需要共用同一張權杖呼叫 API 時，也勾選 **API**。
2. 選擇權限，輸入自己的目前密碼，按 **建立 PAT**。複製 MCP 伺服器網址，並將只會顯示一次的 PAT 存入用戶端的密鑰管理功能。
3. 選擇 **Streamable HTTP**，填入以 `/mcp` 結尾的 HTTPS Gateway 網址。設定用戶端每次請求帶上 `Authorization: Bearer <PAT>`。請勿將 Token 貼到對話、網址或工具參數。
4. 列出工具，先以 `{"page":1}` 呼叫 `list_groups`。從結果選一個群組 ID，作為 `get_workspace` 的 `groupId`。完整對照見[工具清單](../../mcp-coverage.md)。

唯讀可查詢監控資料與匯出。管理員另可修改設定和執行管理操作。兩種角色皆無法管理帳號、權限或憑證。請在 AI 用戶端設定永久刪除、公開資料、升級及回滾前須確認。編輯前先查目前版本。

## 讀取內建操作指南

Vigiloom 在 MCP 初始化時提供共通指引和指南索引，不需要另外安裝 Skill。支援 MCP Resources 的用戶端可以透過 `resources/list` 列出指南，再用 `resources/read` 讀取所需內容。例如，請 Agent「先讀取 `vigiloom://guides/host`，再查這台電腦為什麼停止回傳日誌」。這個 URI 由 MCP 用戶端讀取。

英文指南涵蓋監控、平台維運、故障診斷和問題回報等主題。兩種角色都能閱讀，管理操作仍需對應的 PAT 權限。部分用戶端不會自動讀取資源或把指引提供給模型。升級 Server 後請重新連線，讓用戶端取得新版指引和工具清單。也可直接查看儲存庫中的[指南原文](../../../src/Hosts/Vigiloom.Mcp/Guides/)。

## 試查平台本身

可以請 AI 助理「只查詢 Self 群組，列出健康與異常的服務數、資料時間和需要注意的實例，不修改任何設定」。核對結果時，先在 **監控總覽** 選擇 [Self](self.md)。`get_workspace` 省略 `groupId` 時會排除 Self。要查 Self，先以 `list_groups` 找到 `isSelf=true` 的群組，再傳入它的 ID。

<a id="compare"></a>

## 用唯讀查詢核對監控總覽

> 請查台北機房群組過去 1 小時的磁碟使用率前三名，列出磁碟區、剩餘容量和採樣時間。找出同時段受影響時間最長的服務，列出資料涵蓋情況和逐筆檢查結果。資料不足時請標明，不修改設定。

1. 核對[監控總覽](overview.md#triage)的群組和時段。只要摘要和群組清單時，省略 `hours` 和 `rankBy`。要排名時，呼叫 `get_workspace`，傳入 `hours`（1 或 24）和 `rankBy`（預設 `Cpu`，也可選 `Memory` 或 `Disk`）。本例選 1 和 `Disk`。
2. 檢查 `insights` 的 UTC 起訖時間。主機與服務各最多十筆。Web 的 **最新變化** 合計最多三筆，MCP 在 Agent、Ping、服務各回傳最多三筆。要比對畫面，合併各類的 `recentChanges`，按 `at` 由新到舊取前三筆。若 `unavailable` 或 `changesUnavailable` 為真，請標示資料不完整。
3. 用服務 ID 查[逐筆健康檢查](telemetry.md#health-history)。`list_health_observations` 省略起訖時間時，每個目標只取最近一次結果。查歷史時同時提供 UTC 的 `from` 和 `to`，每次最多七天。若 `hasMore` 為真，保持時段不變，從第 1 頁逐頁往後查。核對[實例依賴項目](self.md)時，先看 `checkedAt` 與 `dependenciesStale`，避免將過期結果當成現況。

## 診斷 Vigiloom 並回報問題

**先診斷。** 請 AI 助理讀取 [平台診斷指南](../../../src/Hosts/Vigiloom.Mcp/Guides/diagnostics.md)。例如：

> 讀取 `vigiloom://guides/diagnostics`。今天台北時間 10:00 到 10:15，Self 群組中只有一個 Network 實例異常。請比對同時段其他實例、健康檢查與日誌，列出能確認的事實、仍缺的證據和下一步。不要修改設定。

如果 MCP 本身無法連線，請在對應 Server 版本的原始碼中開啟 `src/Hosts/Vigiloom.Mcp/Guides/diagnostics.md` 的 **Outside MCP** 段落。只有唯讀權限時，助理會標示無法取得的管理資料。

**再整理草稿。** 請助理參考 [Issue 回報指南](../../../src/Hosts/Vigiloom.Mcp/Guides/issues.md)，例如：

> 讀取 `vigiloom://guides/issues`，把剛才的結果整理成 GitHub Issue 草稿。包含版本、部署方式、影響範圍、重現步驟、預期與實際結果、UTC 時間和去識別化證據。未知資訊請標明，不要直接送出。

[Vigiloom Issues](https://github.com/ChengYen-Tang/Vigiloom/issues) 是公開的。送出前確認標題、內文與附件都已移除密鑰、內網資訊和個人資料。涉及資安漏洞或憑證外洩時，請改走私下通報。

Vigiloom MCP 不會代管 GitHub 憑證。確認內容並明確同意送出後，助理可使用已授權的 GitHub 整合、`gh`、瀏覽器或 API。沒有這些權限也可以複製草稿，自行在瀏覽器回報，無須安裝 `gh`。

## 使用整合工具

獨立工具直接傳入參數。整合工具每次只選一個操作，將參數放在操作名稱底下。沒有參數的操作傳入 `{}`。可用操作及所需權限見[工具對照表](../../mcp-coverage.md#role-and-api-map)。

| 目的 | 工具 | 參數 |
| --- | --- | --- |
| 查看群組詳情 | `query_groups` | `{"get_group":{"id":"<群組 ID>"}}` |
| 查看 24 小時內最新磁碟使用率排名及服務穩定性 | `get_workspace` | `{"groupId":"<群組 ID>","hours":24,"rankBy":"Disk"}` |
| 找出設備目前的 Agent ID | `query_devices` | `{"get_device_agent":{"deviceId":"<設備 ID>"}}` |
| 依 CPU 使用率排序最新程序快照 | `query_host_inventory` | `{"list_host_runtime":{"deviceId":"<設備 ID>","agentId":"<Agent ID>","source":"HostProcesses","sort":"-cpu"}}` |
| 查 TCP 443 的監聽程序 | `query_host_inventory` | `{"list_host_runtime":{"deviceId":"<設備 ID>","agentId":"<Agent ID>","source":"HostListeners","protocol":"tcp","port":443}}` |
| 查看實例和依賴檢查 | `query_applications` | `{"list_application_instances":{"id":"<應用 ID>","page":1}}` |
| 查詢網卡與流量 | `query_host_metrics` | `{"list_host_network":{"deviceId":"<設備 ID>"}}` |
| 查詢逐筆健康檢查 | `query_application_health` | `{"list_health_observations":{"id":"<應用 ID>","from":"<開始 UTC>","to":"<結束 UTC>"}}` |
| 查詢已關機的 VM | `query_virtualization` | `{"list_virtual_machines":{"deviceId":"<主機設備 ID>","power":"Off"}}` |
| 查看獨立 ESXi 的儲存空間與系統服務 | `query_virtualization` | `{"get_esxi_host":{"deviceId":"<主機設備 ID>"}}` |
| 查看 Agent 版本指派進度 | `query_devices` | `{"get_agent_version":{"agentId":"<Agent ID>"}}` |
| 查看 YARA 掃描結果 | `query_yara_scans` | `{"get_yara_scan":{"deviceId":"<設備 ID>","scanId":"<掃描 ID>"}}` |
| 列出排程（管理員） | `read_schedules` | `{"list_schedules":{}}` |

查[程序快照](hosts.md#runtime)時，排序欄位前加 `-` 表示降冪。核對 `appliedSort`，翻頁時維持相同篩選與排序。若 `observedAt` 改變，請從第一頁重新比對。查[網卡流量](hosts.md#traffic)時，以介面卡 ID 對應盤點，核對 Agent ID 與採樣時間。沒有讀值時保留缺值。

查詢 [Hyper-V、KVM](hosts.md#vms) 或[獨立 ESXi](esxi.md#mcp) 時，先讀取 `vigiloom://guides/virtualization`。請使用虛擬化主機的設備 ID。VM 移轉後，比對兩台主機的採集狀態與快照時間。快照過期或無法讀取時，不能判定 VM 已消失。

## 下載資料

以 `export_monitoring_data` 傳入檔案清單。以下範例請替換成實際應用服務 ID 及 UTC 時段。

```json
{"files":[{"kind":"Traces","resourceId":"<application-id>","from":"2026-12-01T00:00:00Z","until":"2026-12-01T01:00:00Z"}]}
```

在五分鐘內將回傳的 `body` 原樣以 JSON POST 到同一個 Gateway 的 `path`，將回應串流寫入本機檔案。妥善保管票券。單檔為 UTF-8 BOM、英文欄名的 CSV，多檔為 ZIP。Python 可使用 `encoding="utf-8-sig"` 搭配 `csv.DictReader`。事件時間線另可使用 `export_event_page` 匯出指定篩選頁。

| 類別 | 查詢範圍 |
| --- | --- |
| HostLogs、HostMetrics | 使用設備 ID。主機效能限最近 24 小時。 |
| Ping | 指定設備 ID、量測位置與對齊五分鐘的 UTC 時間，最多七天。可依目標或介面卡篩選。統計時依 RowType 選 Sample 或 Bucket，避免重複計算。 |
| ServiceLogs、Traces、Incidents | 使用應用服務 ID。若證據查詢達到上限，請縮小時間範圍。 |

其他時間範圍最多 31 天。下載安裝包及上傳離線 KEV 檔時，由用戶端使用既有 MCP 管理員憑證，依工具回傳的方法與路徑傳送檔案。

## 撤銷與疑難排解

從使用者選單的 [個人存取權杖](credentials.md) 撤銷 PAT 後，後續呼叫與尚未使用的下載票券會立即失效。收到 HTTP 401 時請核對權杖、有效期限和 MCP 用途。找不到工具時，先確認權限，再重新連線。
