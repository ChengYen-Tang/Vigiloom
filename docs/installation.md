# Vigiloom 安裝與部署手冊

繁體中文 · [English](installation.en.md)

本手冊以 Server `0.1.0-preview.3` 為例，適用於全新安裝。若選用其他版本，請一併替換範例中的標籤、映像版本與檔名。兩種方式都使用已編譯的服務，無須安裝 .NET SDK。已有平台帳號的使用者可直接看[管理員操作手冊](administrator.md)。

| 部署情境 | 選擇 | 需要準備 |
| --- | --- | --- |
| 用一台主機試用整套平台 | [從 Docker Hub 啟動](#docker) | Linux x64 容器環境、Docker Compose、Bash、curl 和 OpenSSL |
| 由 IT 分別管理服務程序與資料庫 | [從 GitHub Releases 安裝](#native) | Windows 或 Linux x64 主機，以及可用的資料庫、訊息佇列、工作排程和快取 |

<a id="docker"></a>
## 從 Docker Hub 啟動

### 1. 下載對應版本的設定

在部署主機開啟 Bash。以下指令只下載兩個檔案。這份 [Compose 設定](https://github.com/ChengYen-Tang/Vigiloom/blob/server-v0.1.0-preview.3/compose.yaml) 會啟動 SQL Server 2025 Developer、PostgreSQL、Temporal、RabbitMQ、Garnet 與 Vigiloom，適合在隔離環境試用。

```bash
mkdir vigiloom && cd vigiloom && (
  set -e
  mkdir -p packaging/server
  base=https://raw.githubusercontent.com/ChengYen-Tang/Vigiloom/server-v0.1.0-preview.3
  curl -fsSL "$base/compose.yaml" -o compose.yaml
  curl -fsSL "$base/packaging/server/compose-instance.sh" -o packaging/server/compose-instance.sh
)
```

若已經有 SQL Server，可改用同版 Release 的 `vigiloom-deployment-0.1.0-preview.3.tar.gz`。裡面的 `compose.microservices.yaml` 需要先建立外部資料庫，請依包內 `README.md` 和 `container.env.example` 設定。下列指令都使用上方下載的 `compose.yaml`。

<a id="credentials"></a>
### 2. 建立首次安裝設定

確認兩個檔案都已下載後，在 `compose.yaml` 所在目錄執行一次。預覽版要指定完整版本號，`latest` 只隨穩定版更新。以下將 HTTP 限制在部署主機，並啟用 Gateway 自動產生的 HTTPS 憑證。

```bash
umask 077
(
  set -eC
  sql=$(openssl rand -hex 20)
  temporal=$(openssl rand -hex 24)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=0.1.0-preview.3
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_TEMPORAL_PASSWORD=$temporal
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

妥善保存 `.env`，不要提交到 Git。若出現檔案已存在的錯誤，先確認是否為既有部署。重新產生密碼不會同步修改已初始化的資料庫或 RabbitMQ 帳密。

### 3. 下載映像並啟動

```bash
docker compose config --images
```

確認十個 `kenneth850511/vigiloom-` 開頭的映像都使用 `0.1.0-preview.3` 再啟動。若看到 `latest`，請先檢查目前目錄、`.env` 及 shell 內的 `VIGILOOM_IMAGE_TAG`。

```bash
docker compose pull
docker compose up -d --no-build
docker compose ps -a
```

第一次啟動會先等待 SQL Server 就緒。

| 檢查項目 | 預期結果 |
| --- | --- |
| `sql-init`、`migrator` | 依序建立資料庫、套用結構，成功後顯示 `Exited (0)` |
| `temporal`、`postgres` 和其他基礎服務 | 持續執行，有健康檢查的服務應轉為 `healthy` |
| `gateway`、`vigiloom-web` 和七個後端服務 | 持續執行，沒有反覆重新啟動 |

在部署主機開啟 [首次設定](https://localhost:7043/account/setup)。其他電腦請把 `localhost` 換成部署主機的名稱。自動產生的憑證可能尚未受瀏覽器信任，輸入帳密前請確認連線對象與憑證。接著[建立第一位管理員](#setup)。

若頁面無法開啟，先找出哪一個服務未就緒。

```bash
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 temporal gateway vigiloom-web vigiloom-identity
```

若 Docker 回報子網衝突，請在 `.env` 一起調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`。動態分配範圍和 Gateway 固定位址都要在新子網內，且固定 IP 要在動態範圍外。

<a id="storage"></a>
### 4. 保留資料

暫停和恢復服務可用 `docker compose stop` 與 `docker compose start`。如需重建容器，請沿用相同的 Compose 專案名稱、設定檔和資料磁碟區。

| 磁碟區 | 保留內容 |
| --- | --- |
| `sql-data` | 平台帳號、設定、監控資料及排程 |
| `postgres-data`、`rabbitmq-data` | Temporal 工作資料與 RabbitMQ 狀態 |
| `keys`、`packages` | 共用金鑰、Gateway 憑證及已下載的 Agent 套件 |

更換部署目錄前，請記下 `docker compose ls` 顯示的專案名稱。若名稱改變，Compose 可能建立空白磁碟區，讓既有資料看似消失。

**不要在需要保留資料的環境執行 `docker compose down -v`。** 一般的 `docker compose down` 會保留這些具名磁碟區。更新前另行備份資料庫、金鑰和部署設定。

在 Windows Docker Desktop 上請沿用具名磁碟區。直接把 Windows 資料夾掛到 SQL Server 的資料目錄可能導致啟動失敗。

<details>
<summary>從舊版預覽環境升級前要檢查什麼？</summary>

- **資料位置**　先停機並備份。若舊版使用 `data` 或 `VIGILOOM_DATA_PATH`，新版不會自動搬移。將 `sqlserver`、`postgres`、`keys`、`packages` 的內容分別移到對應的 `sql-data`、`postgres-data`、`keys`、`packages` 磁碟區，保留檔案權限。已使用具名磁碟區的項目可沿用。
- **資料庫版本**　SQL Server 升至 2025 後不能直接換回 2022。升級前請先確認能還原先前的備份。
- **既有密碼**　沿用初始化時的 `VIGILOOM_SQL_PASSWORD`、`VIGILOOM_TEMPORAL_PASSWORD`、`VIGILOOM_RABBITMQ_USER` 和 `VIGILOOM_RABBITMQ_PASSWORD`。若需輪替，先在對應的資料庫或 RabbitMQ 更新帳密，再同步修改部署設定。
- **多個 Observability 實例**　首次升級至支援指標彙總壓縮的版本時，先停止全部實例，完成資料庫升級後再一起啟動新版。降版前也要先全部停止，透過對應的降版移轉還原已壓縮的彙總，再啟動舊版。

</details>

<a id="native"></a>
## 從 GitHub Releases 安裝

### 1. 下載並核對服務包

開啟 [Server 發布頁](https://github.com/ChengYen-Tang/Vigiloom/releases/tag/server-v0.1.0-preview.3) 的 **Assets**。選相同版本、相同作業系統的十個服務包與各自的 `.sha256`。每個服務解壓到獨立目錄，保留相依檔案。`vigiloom-deployment-…` 提供部署範例，主程式在各服務自己的壓縮檔中。

在空白目錄執行符合主機系統的指令。以下會下載全部十個套件及校驗檔，逐一驗證 SHA-256 後解壓。若已手動下載，略過迴圈裡的兩行下載指令即可。

**Linux x64** 使用 Bash、curl、sha256sum 與 tar。

```bash
(
  set -e
  version=0.1.0-preview.3
  base="https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
  for service in migrator identity resources network observability operations host-monitoring security web gateway; do
    file="vigiloom-$service-$version-linux-x64.tar.gz"
    curl -fsSLO "$base/$file"
    curl -fsSLO "$base/$file.sha256"
    sha256sum -c "$file.sha256"
    mkdir "$service"
    tar -xzf "$file" -C "$service"
  done
)
```

依下表確認各執行檔有執行權限。例如在下載目錄執行 `chmod +x gateway/Vigiloom.Gateway`。Linux 主機仍需提供 ICU 等系統相依程式庫。

**Windows x64** 使用 PowerShell。

```powershell
$ErrorActionPreference = 'Stop'
$version = '0.1.0-preview.3'
$base = "https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
$services = 'migrator','identity','resources','network','observability','operations','host-monitoring','security','web','gateway'
foreach ($service in $services) {
    $file = "vigiloom-$service-$version-win-x64.zip"
    Invoke-WebRequest "$base/$file" -OutFile $file
    Invoke-WebRequest "$base/$file.sha256" -OutFile "$file.sha256"
    $expected = ((Get-Content "$file.sha256" -Raw).Trim() -split '\s+')[0]
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $expected) { throw "SHA-256 mismatch $file" }
    Expand-Archive -LiteralPath $file -DestinationPath $service
}
```

Windows 執行檔以 `.exe` 結尾。服務包已附 .NET 執行環境，從 `0.1.0-preview.3` 起使用 ReadyToRun（R2R）預先編譯。`Web.Client` 隨 `web` 一起部署。Docker 映像沿用原本的發布方式。

### 2. 準備服務和資料庫

先備妥 SQL Server、使用 PostgreSQL 的 Temporal、RabbitMQ 和 Garnet。下表為單機範例，內部服務只監聽回送位址，使用者和 Agent 透過 Gateway 連線。

| 套件代號 | 執行檔 | 範例連接埠 | SQL 資料庫 | 服務的 `ConnectionStrings__` 後綴 |
| --- | --- | --- | --- | --- |
| `migrator` | `Vigiloom.Migrator` | 一次性執行 | 下列八個資料庫 | 另見下方 |
| `identity` | `Vigiloom.Identity` | 5054 | VigiloomIdentity | `VigiloomIdentity` |
| `resources` | `Vigiloom.Resources` | 5055 | VigiloomResources | `Resources` |
| `network` | `Vigiloom.Network` | 5056 | VigiloomNetwork | `Network` |
| `observability` | `Vigiloom.Observability` | 5057 | VigiloomObservability | `Observability` |
| `operations` | `Vigiloom.Operations` | 5058 | VigiloomOperations | `Operations` |
| `host-monitoring` | `Vigiloom.HostMonitoring` | 5059 | VigiloomHost | `HostMonitoring` |
| `security` | `Vigiloom.Security` | 5060 | VigiloomSecurity | `Security` |
| `web` | `Vigiloom.Web` | 5043 | Vigiloom | `Vigiloom` |
| `gateway` | `Vigiloom.Gateway` | 5044、7043 | — | — |

建立表中的八個空白資料庫，相容性層級至少為 150。Compose 的 `sql-init` 會為新資料庫開啟自動收縮並使用 SIMPLE 復原模式。自行管理 SQL Server 時可依備份需求決定這兩項設定。啟動服務前請在新資料庫套用下列隔離設定。

```sql
ALTER DATABASE [VigiloomHost] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [VigiloomHost] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [VigiloomNetwork] SET READ_COMMITTED_SNAPSHOT ON;
```

### 3. 執行資料庫初始化

為 Migrator 設定以下八個環境變數，每個值都是指向指定資料庫的完整 SQL Server 連線字串。執行帳號需有建立資料表及索引的權限。

| 環境變數 | 資料庫 |
| --- | --- |
| `VIGILOOM_SCHEDULING_SQL_CONNECTION` | Vigiloom |
| `VIGILOOM_IDENTITY_SQL_CONNECTION` | VigiloomIdentity |
| `VIGILOOM_RESOURCES_SQL_CONNECTION` | VigiloomResources |
| `VIGILOOM_NETWORK_SQL_CONNECTION` | VigiloomNetwork |
| `VIGILOOM_HOST_SQL_CONNECTION` | VigiloomHost |
| `VIGILOOM_OBSERVABILITY_SQL_CONNECTION` | VigiloomObservability |
| `VIGILOOM_OPERATIONS_SQL_CONNECTION` | VigiloomOperations |
| `VIGILOOM_SECURITY_SQL_CONNECTION` | VigiloomSecurity |

在 Migrator 目錄執行 `./Vigiloom.Migrator fresh-install`，Windows 使用 `.\Vigiloom.Migrator.exe fresh-install`。確認結束碼為 0。此版本的指令會依序初始化全部八個資料庫。

### 4. 設定並啟動常駐服務

在各服務的執行環境設定下列變數。可參照[本版完整設定](https://github.com/ChengYen-Tang/Vigiloom/blob/server-v0.1.0-preview.3/compose.yaml) 的 `x-platform-env` 和各服務的 `environment`。直接執行程式時，Compose 的 `.env` 不會自動載入。

| 設定 | 單機範例 |
| --- | --- |
| 監聽位置 | 每個內部服務設定自己的 `ASPNETCORE_URLS`，例如 Web 為 `http://127.0.0.1:5043` |
| 服務資料庫 | 按上表設定，例如 Network 使用 `ConnectionStrings__Network` 連到 VigiloomNetwork。`ConnectionStrings__Scheduling` 共用 Vigiloom |
| 服務間連線 | `Services__Identity__Url=http://127.0.0.1:5054`。同樣設定 `Resources`、`Network`、`Observability`、`Operations`、`Security` 和 `Web`。`Host` 與 `HostMonitoring` 都指向 5059 |
| 基礎服務 | `Temporal__Address`、`ConnectionStrings__Garnet` 填入實際主機與埠號。RabbitMQ 設定 `RabbitMQ__HostName`、`RabbitMQ__UserName`、`RabbitMQ__Password` |
| 持久目錄 | 各服務共用 `Vigiloom__DataProtection__KeyRingPath`。Web 與 Resources 另共用 `Vigiloom__AgentPackages__CachePath`。執行帳號須能讀寫 |
| 首次設定 | Web 和 Identity 設定相同的隨機 `Vigiloom__SetupToken`，可用 `openssl rand -hex 32` 產生 |
| 排程與實例 | Security 設定 `Hangfire__Enabled=true`。每個服務實例給一個重啟後不變的 `Vigiloom__SelfTelemetry__InstanceId`，例如 `web-01` |

Gateway 的 `appsettings.json` 已列出各服務的本機路由。核對實際位址與埠號，另設定 `Vigiloom__Gateway__SourceIdentityAddress=http://127.0.0.1:5057`。後端的 `Vigiloom__Gateway__TrustedProxies__0` 填入實際 Gateway 來源 IP，單機範例為 `127.0.0.1`。

若要沿用上述 HTTPS 入口，Gateway 設定 `ASPNETCORE_URLS=http://127.0.0.1:5044`、`Vigiloom__Gateway__AutoCertificate=true`，並設定 `Vigiloom__Gateway__CertificatePath` 為可持久保存的 PFX 路徑，`Vigiloom__Gateway__CertificatePassword` 為憑證密碼。

以各自解壓目錄為工作目錄，先啟動七個後端服務，再啟動 Web 和 Gateway。例如 Linux 在 Web 目錄執行 `./Vigiloom.Web`，Windows 執行 `.\Vigiloom.Web.exe`。讓每個程序持續執行，在部署主機上開啟 [Gateway 就緒檢查](http://127.0.0.1:5044/health/ready)。若看到 `Healthy`，代表 Gateway 能回應。再開啟 [Gateway 首次設定](https://localhost:7043/account/setup) 建立管理員並檢查其他服務。

<a id="setup"></a>
## 建立第一位管理員

第一次開啟設定頁時，請先準備部署密鑰。下圖的「管理員帳號」和「密碼」用於日後登入 Vigiloom。

![建立管理員畫面，依序輸入設定密鑰、管理員帳號、密碼與確認密碼](images/initial-setup.jpg)

1. 開啟 Gateway 的 `/account/setup`。輸入部署時設定的密鑰，Docker 使用 `.env` 裡的 `VIGILOOM_SETUP_TOKEN`，直接執行服務則使用 `Vigiloom__SetupToken`。
2. 填寫管理員帳號、密碼並再次確認密碼。完成後用這組帳密登入。若已有管理員，設定頁會轉往登入或平台頁面。
3. 移除首次設定密鑰，依照部署方式重啟 Web 與 Identity。
   - **Docker Hub**　移除 `compose.yaml` 中兩行 `Vigiloom__SetupToken`，再刪除 `.env` 的 `VIGILOOM_SETUP_TOKEN`。只刪除後者會套用範例預設值。執行 `docker compose up -d --no-deps --force-recreate vigiloom-identity vigiloom-web`。
   - **直接執行服務**　從 Web 和 Identity 移除 `Vigiloom__SetupToken` 環境變數並重啟兩個服務。
4. 重新登入，開啟 **平台管理 → 平台健康與排程**，再到 **監控總覽** 選擇 **Self**，確認平台服務開始回報。若列表空白，檢查各服務能否連到 Observability。

Self 預設收集執行狀態與 HTTP 請求指標。若要排查 DNS、連線或其他 ASP.NET Core 指標，可在相關服務設定 `Vigiloom__SelfTelemetry__DetailedMetrics=true` 並重啟該服務。

把使用者可連線的 Gateway 網址交給平台管理員，接著依[管理員操作手冊](administrator.md)加入第一個監控對象。
