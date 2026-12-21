# 部署 Vigiloom.Mcp

[安裝與部署](README.md) · [English](../../en/installation/mcp.md)

請選擇發布資產中包含 **mcp** 的 Server 版本。手冊其他章節示範的 preview.3 早於此功能。Gateway、Identity、Web、Resources、Operations 和其他服務應使用同一版。先執行該版 Migrator，再發行憑證。

## Docker Compose

預設 Compose 會啟動 `vigiloom-mcp`，從 `kenneth850511/vigiloom-mcp` 拉取與其他服務相同標籤的映像。對外只需要開放 Gateway。從原始碼建置開發環境可在專案根目錄執行下列指令。

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## Windows 或 Linux 服務包

下載支援 MCP 的版本時，將 `mcp` 加進[下載迴圈](packages.md)的服務清單。等 Identity 就緒，再從解壓目錄啟動 `Vigiloom.Mcp`。此服務不需要獨立資料庫。若採用[單機部署](services.md)，可使用下列設定。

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
