# 啟動容器與檢查服務

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/start.md)

[選好部署方式並建立 `.env`](docker.md)後，進入對應的 `docker/` 目錄。只執行下列一節。先看 `config --images`，版本符合預期再繼續。若版本不符，檢查目前目錄、`.env` 和 shell 中的 `VIGILOOM_IMAGE_TAG`。

<a id="bundled"></a>

## 內建 SQL Server

確認 11 個 `kenneth850511/vigiloom-` 映像使用相同的預期標籤。`sql-init` 會等待內建 SQL Server 就緒。

```bash
docker compose config --images
docker compose pull
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

<a id="external-sql"></a>

## 外部 SQL Server

先[準備八個資料庫和連線設定](docker.md#external-sql)。確認 11 個 Vigiloom 映像都使用預期標籤。後續操作都要保留 `-f compose.external-sql.yaml`。

```bash
docker compose -f compose.external-sql.yaml config --images
docker compose -f compose.external-sql.yaml pull
docker compose -f compose.external-sql.yaml up -d --no-build
docker compose -f compose.external-sql.yaml ps -a
docker compose -f compose.external-sql.yaml logs --tail 80 migrator
docker compose -f compose.external-sql.yaml logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

<a id="source"></a>

## 從原始碼建置

從儲存庫的 `docker/` 執行。確認 11 個 Vigiloom 映像都以 `vigiloom-preview-` 開頭、以 `:local` 結尾。兩個 `-f` 的順序要保持一致。

```bash
docker compose -f compose.yaml -f compose.dev.yaml config --images
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
docker compose -f compose.yaml -f compose.dev.yaml ps -a
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 sqlserver sql-init migrator
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

## 檢查啟動結果

| 檢查項目 | 預期結果 |
| --- | --- |
| `sql-init` | 內建 SQL 和開發版成功後顯示 `Exited (0)`。外部 SQL 版沒有此容器 |
| `migrator` | 三種方式都應顯示 `Exited (0)`。若失敗，先查看上方移轉日誌和資料庫權限 |
| `rabbitmq`、`garnet` 和內建的 `sqlserver` | 持續執行，設有健康檢查的服務應轉為 `healthy` |
| `gateway`、`vigiloom-web`、`vigiloom-mcp` 和七個後端服務 | 持續執行，沒有反覆重新啟動 |

在部署主機開啟[首次設定](https://localhost:7043/account/setup)。若從其他電腦連入或調整了 `VIGILOOM_HTTPS_PORT`，請替換主機名稱或連接埠。自動產生的憑證可能尚未受瀏覽器信任，輸入帳密前請確認連線對象與憑證。接著[建立第一位管理員](setup.md)。

若 Docker 回報子網衝突，請在 `.env` 一起調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`。動態分配範圍和 Gateway 固定位址都要在新子網內，且固定 IP 要在動態範圍外。

---

[建立第一位管理員](setup.md) · [保留 Docker 資料與升級前檢查](storage.md)
