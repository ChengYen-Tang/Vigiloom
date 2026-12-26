# 設定並啟動各服務

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/services.md)

在各服務的執行環境設定下列變數。可參照[本版完整設定](../../../docker/compose.yaml) 的 `x-platform-env` 和各服務的 `environment`。直接執行程式時，Compose 的 `.env` 不會自動載入。

| 設定 | 單機範例 |
| --- | --- |
| 監聽位置 | 每個內部服務設定自己的 `ASPNETCORE_URLS`，例如 Web 為 `http://127.0.0.1:5043` |
| 服務資料庫 | 依[服務對照表](databases.md)設定，例如 Network 使用 `ConnectionStrings__Network` 連到 VigiloomNetwork。`ConnectionStrings__Scheduling` 共用 Vigiloom |
| 服務間連線 | `Services__Identity__Url=http://127.0.0.1:5054`。同樣設定 `Resources`、`Network`、`Observability`、`Operations`、`Security` 和 `Web`。`Host` 與 `HostMonitoring` 都指向 5059 |
| 基礎服務 | `ConnectionStrings__Garnet` 填入實際主機與埠號。RabbitMQ 設定 `RabbitMQ__HostName`、`RabbitMQ__Port`、`RabbitMQ__VirtualHost`、`RabbitMQ__UserName`、`RabbitMQ__Password` |
| 持久目錄 | 各服務共用 `Vigiloom__DataProtection__KeyRingPath`。Web 與 Resources 另共用 `Vigiloom__AgentPackages__CachePath`。執行帳號須能讀寫 |
| 首次設定 | Web 和 Identity 設定相同的隨機 `Vigiloom__SetupToken`，可用 `openssl rand -hex 32` 產生 |
| 排程與實例 | Security 設定 `Hangfire__Enabled=true`。每個服務實例給一個重啟後不變的 `Vigiloom__SelfTelemetry__InstanceId`，例如 `web-01` |

Gateway 的 `appsettings.json` 已列出各服務的本機路由。核對實際位址與埠號，另設定 `Vigiloom__Gateway__SourceIdentityAddress=http://127.0.0.1:5057`。後端的 `Vigiloom__Gateway__TrustedProxies__0` 填入實際 Gateway 來源 IP，單機範例為 `127.0.0.1`。

若要沿用本手冊的 HTTPS 入口，Gateway 設定 `ASPNETCORE_URLS=http://127.0.0.1:5044`、`Vigiloom__Gateway__AutoCertificate=true`，並設定 `Vigiloom__Gateway__CertificatePath` 為可持久保存的 PFX 路徑，`Vigiloom__Gateway__CertificatePassword` 為憑證密碼。

以各自解壓目錄為工作目錄，先啟動 Identity、Resources、Network、HostMonitoring、Observability、Operations 和 Security，再啟動 Web、[MCP](mcp.md) 和 Gateway。例如 Linux 在 Web 目錄執行 `./Vigiloom.Web`，Windows 執行 `.\Vigiloom.Web.exe`。讓每個程序持續執行，在部署主機上開啟 [Gateway 就緒檢查](http://127.0.0.1:5044/health/ready)。若看到 `Healthy`，代表 Gateway 可連到 Web 的存活檢查。開啟 [Gateway 首次設定](https://localhost:7043/account/setup) 建立管理員，再到 [Self](../administrator/self.md) 核對其他服務與依賴項目。

---

[建立第一位管理員](setup.md)
