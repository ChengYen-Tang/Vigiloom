# 下載 Compose 設定並建立 .env

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/docker.md)

## 選擇部署方式

從 [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases) 下載對應 Server 版本的 `vigiloom-deployment-<version>.tar.gz`，解壓後進入 `docker/`。這兩種方式會啟動 RabbitMQ、Garnet 和平台服務。Linux 映像已包含 Self 實例辨識腳本，部署主機不需要另外下載。

| 使用情境 | 選擇的檔案 |
| --- | --- |
| 單機試用，包含 SQL Server 2025 Developer | [compose.yaml](../../../docker/compose.yaml) |
| 容器連到現有的 SQL Server | [compose.external-sql.yaml](../../../docker/compose.external-sql.yaml) |

首次安裝可用 `cp -n .env.example .env` 複製[設定範例](../../../docker/.env.example)，填入 SQL、RabbitMQ 密碼與至少 32 個字元的隨機設定密鑰。保留發布包內的映像版本。已部署過的環境請先看[資料保存與升級](storage.md)。

<a id="external-sql"></a>

## 使用現有 SQL Server

1. 在目標 SQL Server 2019 以上的執行個體，用 SSMS 或 sqlcmd 執行 [initialize-databases.sql](../../../docker/initialize-databases.sql)。預設略過已存在的資料庫。若已自行建立，請核對[隔離設定](databases.md)。設定 `@ConfigureExisting = 1` 也會套用 SIMPLE 復原模式與自動收縮，請先確認備份需求。
2. 在 `.env` 填入容器能連到的 `VIGILOOM_SQL_SERVER`（例如 `sql.example.com,1433`）、`VIGILOOM_SQL_USER` 和 `VIGILOOM_SQL_PASSWORD`。該帳號需要八個資料庫的結構移轉權限。分開使用移轉與執行帳號時，可依 [Docker 設定說明](../../../docker/README.md) 指定各資料庫的連線字串。
3. 執行 `docker compose -f compose.external-sql.yaml up -d`。Migrator 會自動建立資料表。接著[檢查啟動結果](start.md)。後續指令請保留相同的 `-f` 參數。

<a id="credentials"></a>

## 自動產生內建 SQL Server 的首次設定

若想自動產生密碼，可用以下指令取代手動複製範例。請在 `compose.yaml` 所在目錄先執行 `version=版本號`，使用完整的 Server 版本號並省略 `server-v`。從原始碼建置時，在專案的 `docker/` 設定 `version=local`，再依[原始碼建置指令](../../../README.md#從原始碼建置)啟動。

```bash
(
  umask 077
  set -eC
  : "${version:?Set the Server version in this shell first}"
  test -f compose.yaml || exit 1
  sql=$(openssl rand -hex 20)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=$version
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

妥善保存 `.env`，不要提交到 Git。若出現檔案已存在的錯誤，先確認是否為既有部署。重新產生密碼不會同步修改已初始化的資料庫或 RabbitMQ 帳密。

---

[啟動容器與檢查服務](start.md)
