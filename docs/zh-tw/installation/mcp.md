# 部署 Vigiloom.Mcp

[安裝與部署](README.md) · [English](../../en/installation/mcp.md)

MCP 與 Web 共用 Gateway。如果前方另有反向代理，請讓 `/mcp` 和 `/mcp/files/…` 路徑通往 Gateway，並保留請求的 `Authorization` 標頭。所有 MCP 請求都需要有效的個人存取權杖（PAT），包含查詢公開資料。

報表匯出另會向同一個 Gateway 的 `/api/v1/exports/download` 發出 POST，請一併轉送。此步驟只傳送工具回傳的短效票券內容，不要附帶 PAT。

## Docker Compose

預設 Compose 會啟動 `vigiloom-mcp`，從 `kenneth850511/vigiloom-mcp` 拉取與其他服務相同標籤的映像。對外只需要開放 Gateway。從原始碼建置時，先在專案的 `docker/` 目錄[建立開發設定](docker.md#credentials)，再啟動開發環境。

```sh
cd docker
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## Windows 或 Linux 服務包

從[服務包](packages.md)解壓 `mcp`，待 Identity 就緒後，在該目錄啟動 `Vigiloom.Mcp`。此服務不需要獨立資料庫。[單機部署](services.md)可使用下列設定。

| 服務 | 設定 | 值 |
| --- | --- | --- |
| MCP | `ASPNETCORE_URLS` | `http://127.0.0.1:5061` |
| MCP | `Services__Identity__Url` | `http://127.0.0.1:5054` |
| Gateway | `Services__vigiloom-mcp__http__0` | `localhost:5061` |

依[服務埠號表](databases.md)設定 Resources、Network、Observability、Operations、HostMonitoring、Web 及 Security 的服務網址。跨主機時使用內部位址，避免對外公開內部 API。多個 Identity 實例應共用 Data Protection 金鑰目錄，讓不同實例都能驗證下載票券。

## 檢查連線

1. 在 MCP 內部位址呼叫 `GET /health/ready`，確認依賴的 Identity 已就緒。可在 Self 群組查看 MCP 實例。
2. 不帶憑證向 HTTPS Gateway 發送 `POST /mcp`，應收到 HTTP 401。
3. [建立允許 MCP 的唯讀 PAT](../administrator/mcp.md)，用支援 Streamable HTTP 的用戶端列出工具。應看得到 `list_groups`，看不到 `delete_group`。
4. 列出資源並讀取 `vigiloom://guides/monitoring`。若工具可用但指南沒有出現，確認用戶端支援 MCP Resources，再重新連線。
