# Vigiloom

繁體中文 · [English](README.en.md)

**你的設備、伺服器與應用服務，都在同一個地方掌握。**

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)

Vigiloom 是一個開源的集中監控平台。從網路設備、伺服器到應用服務，你可以在同一個網頁介面查看運作狀態、追查異常、接收通知，並向使用者分享服務狀態。

> 目前提供 [Server 0.1.0-preview.3](https://github.com/ChengYen-Tang/Vigiloom/releases/tag/server-v0.1.0-preview.3) 預覽版。使用 Docker Hub 時請指定版本，`latest` 只隨穩定版更新。

[IT 安裝與部署手冊](docs/installation.md) · [平台管理員操作手冊](docs/administrator.md)

## 核心功能

### 網路設備與連線監控

追蹤路由器、交換器、伺服器等設備是否可達，查看 Ping 延遲、狀態變化和歷史趨勢。只需要確認連線狀態的設備無須安裝 Agent。網路測速與歷史結果則協助你了解連線品質。

### 伺服器監控與資產盤點

透過 Windows／Linux Agent 掌握 CPU、記憶體、磁碟、程序和作業系統服務，並查看軟體與修補狀態、主機日誌及檔案完整性。從中央介面管理 Agent 設定、版本、更新與回復。

### 應用服務可觀測性

管理員加入應用服務時可指定遙測來源與健康檢查方式。透過 OpenTelemetry、Collector 和健康檢查，查看服務狀態、指標、日誌、追蹤與歷史變化。應用服務擁有獨立身分，不必綁定特定主機。

### 安全監控與漏洞追蹤

從軟體與修補盤點辨識已知漏洞，查看安全設定偏離，並結合安全情報與規則偵測可疑行為。支援 Sigma 規則、IOC 與選配的 YARA 深度感測，協助你從事件與證據釐清問題。

### 異常事件與通知

集中查看異常事件與時間線，追蹤狀態變化及相關證據。管理員可透過介面設定通知方式，包括 LINE，讓需要處理的問題及時送到相關人員手上。

### 公開範圍與資訊分享

管理員可設定群組與設備的可見性。未登入的訪客使用同一個監控介面，只會看到允許公開的項目與統計。

### 群組、權限與整合

依地點、環境或系統建立群組，將同一設備或服務加入多個群組，快速找到相關資源。內建 Administrator 與 Read only 角色，並提供 Web API，讓其他系統與工具整合。

## 開始使用

- **第一次部署**　依[安裝手冊](docs/installation.md#docker)下載 Compose 設定、產生密碼並從 Docker Hub 啟動整套平台。
- **自行管理服務程序**　依[Windows／Linux 安裝步驟](docs/installation.md#native)從 GitHub Releases 下載各服務包。
- **已經有平台**　從[管理員操作手冊](docs/administrator.md)加入設備、安裝 Agent 或接收應用遙測。

## 從原始碼啟動開發環境

在專案根目錄依[首次安裝設定](docs/installation.md#credentials)建立 `.env`。已有設定的環境請沿用原檔。使用支援 Linux 容器的 Docker Compose 執行下列指令，從各服務的 Dockerfile 建置。

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

確認 `sql-init` 和 `migrator` 成功結束後，[建立第一位管理員](docs/installation.md#setup)。後續操作 Compose 時也請保留 `-f compose.yaml -f compose.dev.yaml` 兩個參數。重建或升級前請先閱讀[資料保存注意事項](docs/installation.md#storage)。

## 建置專案

安裝 .NET 11 或更新版本的 SDK 後，在專案目錄執行下列指令。

```sh
dotnet build Vigiloom.slnx --configuration Release
```
