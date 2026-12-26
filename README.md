# Vigiloom

繁體中文 · [English](README.en.md)

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

Vigiloom 是可自行部署的開源監控平台，整合**網路監控、主機效能、應用服務健康與漏洞盤點**。依據點或系統分組，從總覽找出異常，再深入主機查看日誌、軟體版本與修補狀態。

**[安裝與部署](docs/zh-tw/installation/README.md)** · **[管理員操作手冊](docs/zh-tw/administrator/README.md)** · [下載 Server 與 Agent](https://github.com/ChengYen-Tang/Vigiloom/releases)

![監控總覽顯示所選群組的設備連線、服務健康、Agent 心跳與安全事件](docs/zh-tw/images/monitoring-overview.jpg)

## 選擇監控方式

| 監控對象 | 如何接入 | 可以看到什麼 |
| --- | --- | --- |
| 交換器、路由器、印表機等網路設備 | [新增 Ping 目標](docs/zh-tw/administrator/ping.md)，免裝 Agent | 連線狀態、往返延遲、離線時段 |
| Windows 或 Linux 主機 | [安裝 Agent](docs/zh-tw/administrator/agent.md) | CPU、記憶體、磁碟、程序、系統服務、日誌、軟體盤點與[漏洞評估](docs/zh-tw/administrator/security.md) |
| 網站、API 與背景服務 | [設定健康檢查與 OpenTelemetry](docs/zh-tw/administrator/application.md) | 服務可用性、請求量、錯誤率、P95 延遲、日誌與追蹤 |

設備和應用服務都可以加入多個群組。應用服務有獨立身分，不必綁定某台主機。選擇 **Self** 群組，還能[檢查 Vigiloom 各服務實例與依賴項目](docs/zh-tw/administrator/self.md)。

## 漏洞盤點：哪些主機需要優先修補？

收到安全公告時，從**安全監控**查看相關主機的待修補漏洞與嚴重度，再開啟主機的[漏洞與修補](docs/zh-tw/administrator/security.md)，比對受影響的套件、已安裝版本與公告列出的修補版本。主機更新後，等 Agent 再次完成盤點，就能回來核對修補狀態與歷史。

![Windows-VM 漏洞清單，兩筆 Important 和一筆 Critical 漏洞均顯示已修補](docs/zh-tw/images/vulnerability-list.jpg)

圖中 Windows-VM 的三筆漏洞都已標示為「已修補」。點選「查看明細」可追蹤每筆漏洞的修補紀錄。頁面上方的提示表示 Microsoft 公告與更新目錄比對尚未完成，其他漏洞仍可能顯示「未知」。

可用資訊依作業系統與情報來源而異。例如使用 DNF 的 Linux 主機會列出本機快取中的待套用安全更新，方便核對公告與套件版本。

## 使用者反映系統變慢，從哪裡查？

先在總覽選擇受影響的群組和時段，從[事件時間線](docs/zh-tw/administrator/events.md)找到異常開始的時間，再對照應用服務的請求延遲、主機負載和網路測速結果。

| [主機效能](docs/zh-tw/administrator/hosts.md) | [網路測速](docs/zh-tw/administrator/speed.md) |
| --- | --- |
| ![主機 CPU 使用率在 16:20 UTC 左右短暫上升](docs/zh-tw/images/host-performance.jpg) | ![同一張圖比較下載和上傳速率，上傳速率有兩次明顯下降](docs/zh-tw/images/speed-trend.jpg) |
| 找到 CPU 尖峰後，查看前後幾分鐘的主機日誌。 | 比較上下傳是否同時變慢。測速反映平台測速主機所在的網路出口。 |

日常維運也能從同一個平台完成。

- **主機維護**　[批量更新 Agent](docs/zh-tw/administrator/agent-updates.md)，先核對每台主機的套件相容性，再追蹤更新結果。
- **服務健康**　從[健康歷史](docs/zh-tw/administrator/telemetry.md#health-history)查看可用率、資料涵蓋率與異常時段，展開逐筆檢查追查原因。
- **檔案安全**　檢查檔案完整性，或用 [YARA 規則掃描指定檔案](docs/zh-tw/administrator/yara.md)。
- **告警通知**　[設定 LINE 通知](docs/zh-tw/administrator/notifications.md)，把短時間內接連發生的異常彙整成一則訊息。
- **存取與分享**　[設定帳號與公開範圍](docs/zh-tw/administrator/accounts.md)。訪客只能看到公開項目和相應統計。
- **AI 與自動化**　用[個人存取權杖](docs/zh-tw/administrator/credentials.md)授權 API 或 [MCP 用戶端](docs/zh-tw/administrator/mcp.md)，讓 AI 助理查詢監控狀態、分析日誌或匯出報表。

## 快速開始

在一台主機上試用，建議使用 **Docker Compose**。準備可執行 Linux x64 容器的環境、Bash、curl 與 OpenSSL，無須安裝 .NET SDK。

已有 SQL Server 或需要建置本機程式碼時，請先看[三種 Compose 部署方式比較](docs/zh-tw/installation/docker.md)。[外部 SQL Server](docs/zh-tw/installation/docker.md#external-sql) 使用獨立設定檔。

1. 依[部署手冊](docs/zh-tw/installation/docker.md)下載對應版本的 `docker/compose.yaml`，再[產生首次安裝用的 `.env`](docs/zh-tw/installation/docker.md#credentials)。
2. 確認 `VIGILOOM_IMAGE_TAG` 與選用的 Server 版本相同。在 `compose.yaml` 所在目錄執行下列指令。

   ```bash
   docker compose pull
   docker compose up -d --no-build
   docker compose ps -a
   ```

3. 等待 `sql-init` 和 `migrator` 都顯示 `Exited (0)`，在部署主機開啟[首次設定](https://localhost:7043/account/setup)，依指引[建立第一位管理員並移除設定密鑰](docs/zh-tw/installation/setup.md)。
4. 登入後先到 **監控總覽 → Self** 確認平台服務正在回報，再[新增第一台 Ping 設備](docs/zh-tw/administrator/ping.md)。

若要在 Windows 或 Linux 上分別管理各服務，請依[GitHub Releases 安裝步驟](docs/zh-tw/installation/packages.md)下載內含 .NET 執行環境的服務包。已有部署的使用者，升級前請先確認[資料保存與備份方式](docs/zh-tw/installation/storage.md)。

## 從原始碼建置

在儲存庫根目錄使用 .NET 11 SDK 建置方案。

```sh
dotnet build Vigiloom.slnx --configuration Release
```

要用 Docker 執行本機程式碼，請在 `docker/` 沿用既有的 `.env`，首次執行才需要[建立設定檔](docs/zh-tw/installation/docker.md#credentials)。同時載入 [compose.yaml](docker/compose.yaml) 與 [compose.dev.yaml](docker/compose.dev.yaml)，即可從各服務的 Dockerfile 建置映像。後續操作這套開發環境時也請保留兩個 `-f` 參數。

```sh
cd docker
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## 授權

Vigiloom 採用 [Apache License 2.0](LICENSE)。
