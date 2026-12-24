# 啟動容器與檢查服務

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/start.md)

在[建立 `.env`](docker.md#credentials) 後，留在 `compose.yaml` 所在目錄，先確認映像版本。

外部 SQL 版請在每個 `docker compose` 後加上 `-f compose.external-sql.yaml`。此模式直接啟動 `migrator`，不會執行 `sqlserver` 和 `sql-init`，檢查日誌時也請略過這兩項。

```bash
docker compose config --images
```

確認 11 個 `kenneth850511/vigiloom-` 映像都使用選定的版本，包括 `vigiloom-mcp` 和一次性執行的 `vigiloom-migrator`。若標籤不符，檢查目前目錄、`.env` 與 shell 中的 `VIGILOOM_IMAGE_TAG`。

```bash
docker compose pull
docker compose up -d --no-build
docker compose ps -a
```

第一次啟動會先等待 SQL Server 就緒。

| 檢查項目 | 預期結果 |
| --- | --- |
| `sql-init`、`migrator` | 依序建立資料庫、套用結構，成功後顯示 `Exited (0)` |
| `rabbitmq` 和其他基礎服務 | 持續執行，有健康檢查的服務應轉為 `healthy` |
| `gateway`、`vigiloom-web`、`vigiloom-mcp` 和七個後端服務 | 持續執行，沒有反覆重新啟動 |

在部署主機開啟 [首次設定](https://localhost:7043/account/setup)。其他電腦請把 `localhost` 換成部署主機的名稱。自動產生的憑證可能尚未受瀏覽器信任，輸入帳密前請確認連線對象與憑證。接著[建立第一位管理員](setup.md)。

若頁面無法開啟，先找出哪一個服務未就緒。

```bash
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 rabbitmq gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

若 Docker 回報子網衝突，請在 `.env` 一起調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`。動態分配範圍和 Gateway 固定位址都要在新子網內，且固定 IP 要在動態範圍外。

---

[建立第一位管理員](setup.md) · [保留 Docker 資料與升級前檢查](storage.md)
