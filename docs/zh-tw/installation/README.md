# 安裝與部署

[文件首頁](../README.md) · [English](../../en/installation/README.md)

使用發布版本時，從 [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases) 選擇含 `vigiloom-mcp-` 套件的 **Server** 發布。記下 `server-v` 後面的完整版本號（含預發版後綴），所有服務、映像與設定都使用同一版本。Agent 另外發布。使用預建映像或服務包都無須安裝 .NET SDK。

| 部署情境 | 選擇 | 需要準備 |
| --- | --- | --- |
| 用一台主機試用整套平台 | [從 Docker Hub 啟動](docker.md) | Linux x64 容器環境、Docker Compose、Bash、curl 和 OpenSSL |
| 使用現有 SQL Server 啟動容器 | [外部 SQL Server](docker.md#external-sql) | Linux x64 容器環境、Docker Compose、SQL Server 2019 以上 |
| 驗證本機程式碼 | [從原始碼建置](docker.md#source) | 完整儲存庫、Linux x64 容器環境、Docker Compose |
| 由 IT 分別管理服務程序與資料庫 | [從 GitHub Releases 安裝](packages.md) | Windows 或 Linux x64 主機、SQL Server、RabbitMQ 和 Garnet |

## Docker Compose

1. [選擇 Compose 部署方式並建立 .env](docker.md)
2. [啟動容器與檢查服務](start.md)
3. [建立第一位管理員](setup.md)
4. [暫停、恢復與更新容器](storage.md)

## GitHub Releases

1. [下載與驗證 Windows 或 Linux 服務包](packages.md)
2. [準備基礎服務與初始化資料庫](databases.md)
3. [設定並啟動各服務](services.md)
4. [建立第一位管理員](setup.md)

## 安裝後檢查

[確認 MCP 連線及授權](mcp.md) · [檢查 Self 服務與依賴項目](../administrator/self.md)

## 既有部署

[保留 Docker 資料與升級前檢查](storage.md)
