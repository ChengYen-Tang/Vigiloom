# 透過 MCP 連接 AI 用戶端

[管理員操作手冊](README.md) · [部署方式](../installation/mcp.md) · [English](../../en/administrator/mcp.md)

1. 開啟右上角使用者選單，選擇 **個人存取權杖 → 建立 PAT**。填入名稱與有效天數（預設 30 天，可填 1～365 天，填 `0` 表示永不到期），勾選 **MCP**。需要共用同一張權杖呼叫 API 時，也勾選 **API**。
2. 選擇權限，輸入自己的目前密碼，按 **建立 PAT**。複製 MCP 伺服器網址，並將只會顯示一次的 PAT 存入用戶端的密鑰管理功能。
3. 選擇 **Streamable HTTP**，填入以 `/mcp` 結尾的 HTTPS Gateway 網址。設定用戶端每次請求帶上 `Authorization: Bearer <PAT>`。請勿將 Token 貼到對話、網址或工具參數。
4. 列出工具，先以 `{"page":1}` 呼叫 `list_groups`。從結果選一個群組 ID，作為 `get_workspace` 的 `groupId`。完整對照見[工具清單](../../mcp-coverage.md)。

唯讀可查詢監控資料與匯出。管理員另可修改設定和執行管理操作。兩種角色皆無法管理帳號、權限或憑證。請在 AI 用戶端設定永久刪除、公開資料、升級及回滾前須確認。編輯前先查目前版本。

## 讀取內建操作指南

Vigiloom 在 MCP 初始化時提供共通指引和指南索引，不需要另外安裝 Skill。支援 MCP Resources 的用戶端可以透過 `resources/list` 列出指南，再用 `resources/read` 讀取所需內容。例如，請 Agent「先讀取 `vigiloom://guides/host`，再查這台電腦為什麼停止回傳日誌」。這個 URI 由 MCP 用戶端讀取。

十篇英文指南涵蓋監控總覽、異常調查、網路、主機、Agent、應用觀測、安全、報表、資源管理及平台維運。兩種角色都能閱讀，管理操作仍需對應的 PAT 權限。部分用戶端不會自動讀取資源或把指引提供給模型。升級 Server 後請重新連線，讓用戶端取得新版指引和工具清單。也可直接查看儲存庫中的[指南原文](../../../src/Hosts/Vigiloom.Mcp/Guides/)。

## 使用整合工具

更新後請重新載入用戶端的工具清單。每次只選一個操作，把參數放在操作名稱底下。沒有參數時傳入 `{}`。原本直接呼叫的工具若已整合，請依[工具對照表](../../mcp-coverage.md#role-and-api-map)更新呼叫方式。

| 目的 | 工具 | 參數 |
| --- | --- | --- |
| 查看群組詳情 | `query_groups` | `{"get_group":{"id":"<群組 ID>"}}` |
| 查看 Agent 版本指派進度 | `query_devices` | `{"get_agent_version":{"agentId":"<Agent ID>"}}` |
| 查看 YARA 掃描結果 | `query_yara_scans` | `{"get_yara_scan":{"deviceId":"<設備 ID>","scanId":"<掃描 ID>"}}` |
| 列出排程（管理員） | `read_schedules` | `{"list_schedules":{}}` |

## 下載資料

以 `export_monitoring_data` 傳入檔案清單。以下範例請替換成實際應用服務 ID 及 UTC 時段。

```json
{"files":[{"kind":"Traces","resourceId":"<application-id>","from":"2026-12-01T00:00:00Z","until":"2026-12-01T01:00:00Z"}]}
```

在五分鐘內將回傳的 `body` 原樣以 JSON POST 到同一個 Gateway 的 `path`，將回應串流寫入本機檔案。妥善保管票券。單檔為 UTF-8 BOM、英文欄名的 CSV，多檔為 ZIP。Python 可使用 `encoding="utf-8-sig"` 搭配 `csv.DictReader`。事件時間線另可使用 `export_event_page` 匯出指定篩選頁。

| 類別 | 查詢範圍 |
| --- | --- |
| HostLogs、HostMetrics | 使用設備 ID。主機效能每次最多 24 小時。 |
| Ping | 指定設備 ID、量測位置與對齊五分鐘的 UTC 時間，最多七天。可依目標或介面卡篩選。統計時依 RowType 選 Sample 或 Bucket，避免重複計算。 |
| ServiceLogs、Traces、Incidents | 使用應用服務 ID。若證據查詢達到上限，請縮小時間範圍。 |

其他時間範圍最多 31 天。下載安裝包及上傳離線 KEV 檔時，由用戶端使用既有 MCP 管理員憑證，依工具回傳的方法與路徑傳送檔案。

在 API 分頁撤銷憑證後，後續呼叫與尚未使用的下載票券會立即失效。收到 HTTP 401 時請檢查憑證是否有效、過期或已撤銷。找不到某個工具時，請先確認是否需要管理員權限。
