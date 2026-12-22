# 下載 Compose 設定並建立 .env

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/docker.md)

## 下載對應版本的設定

在部署主機開啟 Bash，從[發布頁](https://github.com/ChengYen-Tang/Vigiloom/releases)複製 Server 版本號，省略 `server-v`。以下兩段指令請在同一個終端機執行。根目錄的 [Compose](../../../compose.yaml) 包含 SQL Server 2025 Developer、PostgreSQL、Temporal、RabbitMQ、Garnet 和 Vigiloom 服務，適合隔離環境試用。

```bash
read -r -p "Server version (without server-v): " version &&
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] &&
mkdir vigiloom && cd vigiloom && (
  set -e
  mkdir -p packaging/server
  base=https://raw.githubusercontent.com/ChengYen-Tang/Vigiloom/server-v$version
  curl -fsSL "$base/compose.yaml" -o compose.yaml
  curl -fsSL "$base/packaging/server/compose-instance.sh" -o packaging/server/compose-instance.sh
)
```

若已經有 SQL Server，可改用同版 Release 的 `vigiloom-deployment-<version>.tar.gz`。裡面的 `compose.microservices.yaml` 需要先建立外部資料庫，請依包內 `README.md` 和 `container.env.example` 設定。下列指令都使用上方下載的 `compose.yaml`。

<a id="credentials"></a>

## 建立首次安裝設定

確認兩個檔案都已下載後，在 `compose.yaml` 所在目錄執行一次。請固定完整版本號，`latest` 只隨穩定版更新。以下將 HTTP 限制在部署主機，並啟用 Gateway 自動產生的 HTTPS 憑證。

若在原始碼目錄使用 `compose.dev.yaml`，請略過下載步驟，先在 Bash 設定 `version=local`，再執行下方指令。啟動時請使用[原始碼建置指令](../../../README.md#從原始碼建置)。

```bash
(
  umask 077
  set -eC
  : "${version:?Set the Server version in this shell first}"
  test -f compose.yaml && test -f packaging/server/compose-instance.sh || exit 1
  sql=$(openssl rand -hex 20)
  temporal=$(openssl rand -hex 24)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=$version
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

---

[啟動容器與檢查服務](start.md)
