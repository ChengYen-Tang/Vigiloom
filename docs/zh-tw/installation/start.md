# 啟動容器與檢查服務

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/start.md)

[選好基礎設施並填妥 `.env`](docker.md) 後，在 `docker/` 操作。所有指令都會沿用 `COMPOSE_FILE`，另外指定 `-f` 會取代這份清單。

<a id="bundled"></a>
<a id="external-sql"></a>

## 啟動前先核對

```sh
docker compose config --services
docker compose config --images
```

應有 10 個平台服務及 `migrator`。內建 SQL 加上 `sqlserver`、`sql-init`，內建 RabbitMQ 和 Garnet 各多一個容器。各服務執行一個實例時，全部內建共 15 個容器，全部外部共 11 個。若多出不需要的服務，先檢查 `.env` 和 shell 的 `COMPOSE_FILE`。使用外部 SQL 時，先[準備八個資料庫](docker.md#external-sql)。

## Docker Hub 映像

確認 11 個 `kenneth850511/vigiloom-` 映像標籤符合預期，再執行下列指令。

```sh
docker compose pull
docker compose up -d --no-build
```

<a id="source"></a>

## 從原始碼建置

在完整儲存庫依[開發設定](docker.md#source)加入 `compose.dev.yaml`，確認 11 個平台映像名稱以 `vigiloom-preview-` 開頭、以 `:local` 結尾。直接執行 `docker compose up -d --build`，略過上方 Docker Hub 指令。

## 檢查啟動結果

各種組合都使用下列指令。若需要查內建服務的日誌，再對 `config --services` 中的名稱執行 `docker compose logs --tail 80 服務名稱`。外部服務請到各自的主機檢查。

```sh
docker compose ps -a
docker compose logs --tail 80 migrator
docker compose logs --tail 80 gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

| 檢查項目 | 預期結果 |
| --- | --- |
| `sql-init` | 使用內建 SQL 時成功後顯示 `Exited (0)`。外部 SQL 版沒有此容器 |
| `migrator` | 所有組合都應顯示 `Exited (0)`。若失敗，先查看上方移轉日誌和資料庫權限 |
| 內建的 `rabbitmq`、`garnet`、`sqlserver` | 持續執行，設有健康檢查的服務應轉為 `healthy` |
| `gateway`、`vigiloom-web`、`vigiloom-mcp` 和七個後端服務 | 持續執行，沒有反覆重新啟動 |

在部署主機開啟[首次設定](https://localhost:7043/account/setup)。若從其他電腦連入或調整了 `VIGILOOM_HTTPS_PORT`，請替換主機名稱或連接埠。自動產生的憑證可能尚未受瀏覽器信任，輸入帳密前請確認連線對象與憑證。接著[建立第一位管理員](setup.md)。

若 Docker 回報子網衝突，請在 `.env` 一起調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`。動態分配範圍和 Gateway 固定位址都要在新子網內，且固定 IP 要在動態範圍外。

---

[建立第一位管理員](setup.md) · [保留 Docker 資料與升級前檢查](storage.md)
