# 安裝與部署

[文件首頁](../README.md) · [English](../../en/installation/README.md)

本手冊以 Server `0.1.0-preview.3` 為例，適用於全新安裝。若選用其他版本，請一併替換範例中的標籤、映像版本與檔名。兩種方式都使用已編譯的服務，無須安裝 .NET SDK。已有平台帳號的使用者可直接看[管理員操作手冊](../administrator/README.md)。

[部署 MCP 服務](mcp.md)

| 部署情境 | 選擇 | 需要準備 |
| --- | --- | --- |
| 用一台主機試用整套平台 | [從 Docker Hub 啟動](docker.md) | Linux x64 容器環境、Docker Compose、Bash、curl 和 OpenSSL |
| 由 IT 分別管理服務程序與資料庫 | [從 GitHub Releases 安裝](packages.md) | Windows 或 Linux x64 主機，以及可用的資料庫、訊息佇列、工作排程和快取 |

## Docker Compose

1. [下載 Compose 設定並建立 .env](docker.md)
2. [啟動容器與檢查服務](start.md)
3. [建立第一位管理員](setup.md)

## GitHub Releases

1. [下載與驗證 Windows 或 Linux 服務包](packages.md)
2. [準備基礎服務與初始化資料庫](databases.md)
3. [設定並啟動各服務](services.md)
4. [建立第一位管理員](setup.md)

## 既有部署

[保留 Docker 資料與升級前檢查](storage.md)
