# Vigiloom

[English](README.md) · 繁體中文

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Ask DeepWiki](https://img.shields.io/badge/Ask-DeepWiki-2160CD)](https://deepwiki.com/ChengYen-Tang/Vigiloom)

Vigiloom 是可自行部署的開源監控平台，整合**網路監控、主機效能、應用服務健康與漏洞盤點**。依據點或系統分組，從[監控總覽比較主機負載與服務穩定性](docs/zh/administrator/overview.md#triage)，再深入主機查看日誌、軟體版本與修補狀態。

**[安裝與部署](docs/zh/installation/README.md)** · **[管理員操作手冊](docs/zh/administrator/README.md)** · [下載 Server 與 Agent](https://github.com/ChengYen-Tang/Vigiloom/releases)

![監控總覽顯示近期告警、主機 CPU 排名、CPU 與記憶體使用率散佈圖，以及 24 小時服務穩定性時間軸](docs/zh/images/monitoring-overview.jpg)

## 選擇監控方式

| 監控對象 | 如何接入 | 可以看到什麼 |
| --- | --- | --- |
| 交換器、路由器、印表機等網路設備 | [新增 Ping 目標](docs/zh/administrator/ping.md)，免裝 Agent | 連線狀態、往返延遲、離線時段 |
| VMware ESXi 主機 | [直連主機管理 API](docs/zh/administrator/esxi.md)，免裝 Agent | 主機效能、網卡、Datastore、診斷日誌與目前的虛擬機器清單 |
| Windows 或 Linux 主機 | [安裝 Agent](docs/zh/administrator/agent.md) | CPU、記憶體、磁碟、[各網卡流量](docs/zh/administrator/hosts.md#traffic)、[程序與監聽埠](docs/zh/administrator/hosts.md#runtime)、系統服務、日誌、軟體盤點與[漏洞評估](docs/zh/administrator/security.md) |
| Hyper-V 或 KVM 主機 | [在虛擬化主機上安裝 Agent](docs/zh/administrator/hosts.md#vms) | 最新的虛擬機器清單、電源狀態與可用的資源讀值 |
| 網站、API 與背景服務 | [設定健康檢查與 OpenTelemetry](docs/zh/administrator/application.md) | 服務可用性、請求量、錯誤率、P95 延遲、日誌與追蹤 |

設備和應用服務都可以加入多個群組。應用服務有獨立身分，不必綁定某台主機。選擇 **Self** 群組，還能[檢查 Vigiloom 各服務實例與依賴項目](docs/zh/administrator/self.md)。

## 漏洞盤點：哪些主機需要優先修補？

收到安全公告時，先從 **安全監控** 找出待修補的主機和嚴重度，再開啟主機的[漏洞與修補](docs/zh/administrator/security.md)。Windows 可核對安裝的 KB 和取代關係，Fedora 可比對 RPM 版本與安全公告。主機更新後，等 Agent 再次完成盤點，從 **查看明細 → 查看修補紀錄** 確認結果。

![Windows-VM 漏洞清單，兩筆 Important 和一筆 Critical 漏洞均顯示已修補](docs/zh/images/vulnerability-list.jpg)

圖中 Windows-VM 的三筆漏洞都標示為 **已修補**。上方的提示表示 Microsoft 公告與更新目錄的比對仍不完整，其他漏洞可能因證據不足而顯示 **無法判定**。

可用資訊依作業系統與情報來源而異。例如使用 DNF 的 Linux 主機會列出本機快取中的待套用安全更新，方便核對公告與套件版本。

## 使用者反映系統變慢，從哪裡查？

先在總覽選擇受影響的群組和時段，從[事件時間線](docs/zh/administrator/events.md)找到異常開始的時間，再對照應用服務的請求延遲、主機負載和網路測速結果。

| [主機效能](docs/zh/administrator/hosts.md) | [網路測速](docs/zh/administrator/speed.md) |
| --- | --- |
| ![主機 CPU 和記憶體使用量與各磁碟區的剩餘空間](docs/zh/images/host-performance.jpg) | ![在同一張趨勢圖比較下載和上傳速率](docs/zh/images/speed-trend.jpg) |
| 找到 CPU 尖峰後，查看前後幾分鐘的主機日誌。 | 比較上下傳是否同時變慢。測速反映平台測速主機所在的網路出口。 |

日常維運也能從同一個平台完成。

- **主機維護**　[批量更新 Agent](docs/zh/administrator/agent-updates.md)，先核對每台主機的套件相容性，再追蹤更新結果。
- **服務健康**　從[健康歷史](docs/zh/administrator/telemetry.md#health-history)查看可用率、資料涵蓋率與異常時段，展開逐筆檢查追查原因。
- **檔案安全**　檢查檔案完整性，或用 [YARA 規則掃描指定檔案](docs/zh/administrator/yara.md)。
- **告警通知**　[設定 LINE 通知](docs/zh/administrator/notifications.md)，把短時間內接連發生的異常彙整成一則訊息。
- **存取與分享**　[設定帳號與公開範圍](docs/zh/administrator/accounts.md)。訪客只能看到公開項目和相應統計。
- **AI 與自動化**　用[個人存取權杖](docs/zh/administrator/credentials.md)授權 API 或 [MCP 用戶端](docs/zh/administrator/mcp.md)，讓 AI 助理比對群組排名、查詢虛擬機器、分析日誌或匯出報表。

## 快速開始

在一台主機上試用，建議使用 **Docker Compose**。準備可執行 Linux x64 容器的環境、Bash、curl 與 OpenSSL，無須安裝 .NET SDK。

已有 SQL Server、RabbitMQ 或 Garnet 時，可[分別選擇內建或外部服務](docs/zh/installation/docker.md#modules)。

1. 依[部署手冊](docs/zh/installation/docker.md)解壓對應版本的完整 `docker/` 目錄，再[產生首次安裝用的 `.env`](docs/zh/installation/docker.md#credentials)。
2. 確認 `VIGILOOM_IMAGE_TAG` 與選用的 Server 版本相同。在 `compose.yaml` 所在目錄執行下列指令。

   ```bash
   docker compose pull
   docker compose up -d --no-build
   docker compose ps -a
   ```

3. 確認 `migrator` 顯示 `Exited (0)`。使用內建 SQL Server 時，`sql-init` 也應顯示 `Exited (0)`。在部署主機開啟[首次設定](https://localhost:7043/account/setup)，依指引[建立第一位管理員並移除設定密鑰](docs/zh/installation/setup.md)。
4. 登入後先到 **監控總覽 → Self** 確認平台服務正在回報，再[新增第一台 Ping 設備](docs/zh/administrator/ping.md)。

若要在 Windows 或 Linux 上分別管理各服務，請依[GitHub Releases 安裝步驟](docs/zh/installation/packages.md)下載內含 .NET 執行環境的服務包。已有部署的使用者，升級前請先確認[資料保存與備份方式](docs/zh/installation/storage.md)。

## 從原始碼建置

在儲存庫根目錄使用 .NET 11 SDK 建置方案。

```sh
dotnet build Vigiloom.slnx --configuration Release
```

要用 Docker 執行本機程式碼，請依[開發部署說明](docs/zh/installation/docker.md#source)在 `docker/.env` 的 `COMPOSE_FILE` 最後加上 `,compose.dev.yaml`，保留需要的基礎設施。

```sh
cd docker
docker compose up -d --build
```

## 授權

Vigiloom 採用 [Apache License 2.0](LICENSE)。
