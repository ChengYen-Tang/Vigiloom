# Vigiloom

**你的設備、伺服器與應用服務，都在同一個地方掌握。**

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)

Vigiloom 是一個開源的集中監控平台。從網路設備、伺服器到應用服務，你可以在同一個網頁介面查看運作狀態、追查異常、接收通知，並向使用者分享服務狀態。

> **開發中：** 以下介紹 Vigiloom 完整的產品規劃；目前尚未提供完整功能或正式版本。

![Vigiloom 監控總覽的設計示意圖](docs/design/Vigiloom-UI-Concept-2-Revision-2.png)

*介面設計示意，畫面中的資料與功能並非目前產品的實際狀態。*

## 核心功能

### 網路設備與連線監控

追蹤路由器、交換器、伺服器等設備是否可達，查看 Ping 延遲、狀態變化和歷史趨勢。只需要確認連線狀態的設備無須安裝 Agent；網路測速與歷史結果則協助你了解連線品質。

### 伺服器監控與資產盤點

透過 Windows／Linux Agent 掌握 CPU、記憶體、磁碟、程序和作業系統服務，並查看軟體與修補狀態、主機日誌及檔案完整性。從中央介面管理 Agent 設定、版本、更新與回復。

### 應用服務可觀測性

結合 OpenTelemetry、Collector 和 Health Checks，查看服務健康狀態、指標、日誌、追蹤與歷史變化。新服務先經管理員確認，再正式加入監控；應用服務擁有獨立身分，不必綁定特定主機。

### 安全監控與漏洞追蹤

從軟體與修補盤點辨識已知漏洞，查看安全設定偏離，並結合安全情報與規則偵測可疑行為。支援 Sigma 規則、IOC 與選配的 YARA 深度感測，協助你從事件與證據釐清問題。

### 異常事件與通知

集中查看異常事件與時間線，追蹤狀態變化及相關證據。管理員可透過介面設定通知方式，包括 LINE，讓需要處理的問題及時送到相關人員手上。

### 狀態頁與資訊分享

選擇要公開的設備和服務，透過狀態頁呈現簡易狀態與歷史；內部設備和進階資訊則保留給登入使用者。公開範本讓你選擇適合分享的資訊，公開設備預設不顯示 IP。

### 群組、權限與整合

依地點、環境或系統建立群組，將同一設備或服務加入多個群組，快速找到相關資源。內建 Administrator 與 Read only 角色，並提供 Web API，讓其他系統與工具整合。

## 使用 Docker Compose

安裝並啟動支援 Linux 容器的 Docker 與 Compose，然後在專案目錄執行下列指令。

```sh
docker compose up -d
```

Compose 會從 Docker Hub 拉取 `kenneth850511/vigiloom-*` 的 `latest`，並啟動 SQL Server、PostgreSQL、Temporal、RabbitMQ 和 Garnet。首次啟動會初始化資料庫。正式版發布後才會有 `latest`，也可以在 `.env` 設定 `VIGILOOM_IMAGE_TAG` 使用已發布的指定版本。

啟動後，開啟 `http://<電腦的 IP>:5044`，進入首次設定頁面建立管理員。預設設定代碼為 `VigiloomPreviewSetupToken-ChangeMe-2026`。其他電腦和 Agent 可以用這台電腦可連線的 IP 或網域連線。

開發時，加入 `compose.dev.yaml` 從各服務的 Dockerfile 建置。修改原始碼後可用同一指令重建。

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

預覽版使用 Docker 具名磁碟區保存 SQL Server、PostgreSQL、RabbitMQ、平台金鑰與 Agent 套件。在同一個 Compose 專案下，執行 `docker compose down` 再啟動會沿用這些資料。**請勿加上 `-v`，以免刪除磁碟區及資料。**

若從舊版升級，請先停機並備份原有的 `data` 目錄或 `VIGILOOM_DATA_PATH` 指定的位置。新版預覽設定不會自動搬移這些檔案。請在啟動前將 `sqlserver`、`postgres`、`keys`、`packages` 目錄的內容分別移入同一專案的 `sql-data`、`postgres-data`、`keys`、`packages` 磁碟區，保留原有檔案權限。已使用具名磁碟區的項目可直接沿用。

若部署多個應用觀測服務實例，升級至支援指標彙總壓縮的版本時，請先停止所有應用觀測實例，完成資料庫升級後再一起啟動新版。若需降版，須先停止所有實例並執行對應的資料庫降版移轉，將已壓縮的彙總還原後再啟動舊版。

Self 群組的服務預設收集執行狀態與 HTTP 請求指標。需要排查 DNS、連線或其他 ASP.NET Core 指標時，可在要診斷的服務設定 `Vigiloom__SelfTelemetry__DetailedMetrics=true` 並重新啟動該服務。

RabbitMQ 預設帳號為 `vigiloom`，密碼為 `P@ssw0rd`；可透過 `VIGILOOM_RABBITMQ_USER` 和 `VIGILOOM_RABBITMQ_PASSWORD` 設定。初始化後若要更改帳密，需先在 RabbitMQ 更新，再同步修改設定。

Windows Docker Desktop 直接掛載 Windows 磁碟目錄時，SQL Server 可能無法啟動；這種部署方式尚未通過驗證，請使用 Linux 檔案系統中的資料目錄。

此設定供預覽使用，SQL Server 與 PostgreSQL 的預設密碼皆為 `P@ssw0rd`。可透過 `VIGILOOM_SQL_PASSWORD`、`VIGILOOM_TEMPORAL_PASSWORD` 和 `VIGILOOM_SETUP_TOKEN` 環境變數或根目錄 `.env` 修改密碼及設定代碼。初始化資料庫後，不能只修改環境變數就更改既有資料庫密碼。預設使用 HTTP；如需自動產生 HTTPS 憑證，可將 `VIGILOOM_GATEWAY_AUTO_CERTIFICATE` 設為 `true`，並透過 7043 埠連線。

若沿用舊版 Preview 的資料，請先備份資料庫；SQL Server 升至 2025 後不能直接換回 2022。原先未自訂密碼的使用者，需在 `.env` 保留舊密碼，才能繼續使用既有資料：

```dotenv
VIGILOOM_SQL_PASSWORD=VigiloomPreview!2026
VIGILOOM_TEMPORAL_PASSWORD=VigiloomTemporalPreview
```

## 建置專案

安裝 .NET 11 或更新版本的 SDK 後，在專案目錄執行：

```sh
dotnet build Vigiloom.slnx --configuration Release
```

要在本機啟動平台及執行測試，請參考[開發環境快速開始](docs/getting-started.md)。
