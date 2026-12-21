# 設定 Collector 並驗證遙測

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/telemetry.md)

先[建立來源並加入應用服務](application.md)。以下沿用「訂單 API」的設定。

根目錄的 Compose 套件沒有啟動外部應用使用的 Collector。已有 OpenTelemetry SDK 的應用可依[應用環境變數範例](../../../deploy/collector/application.env.example)設定。以下以[雙來源 Collector 範例](../../../deploy/collector/isolated-sources.example.yaml)的來源 A 說明，請換成實際主機名稱與憑證。

| 傳送方向 | 設定 |
| --- | --- |
| 訂單 API → Collector | 應用使用下方設定。另在密鑰設定中提供 `OTEL_EXPORTER_OTLP_HEADERS`，使送出的 `Authorization` 標頭為 `Bearer <來源 A 入口密鑰>`，與 Collector 的 `VIGILOOM_INGRESS_A_TOKEN` 相符 |
| Collector → Gateway | 設定 `VIGILOOM_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp`。`VIGILOOM_SOURCE_A_TOKEN` 填入平台發行的來源憑證，範例中的 exporter 會加上 Bearer 標頭 |

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://collector.example:4318
```

Collector 以 OTLP/HTTP protobuf 分別送往上述 Gateway 路徑下的 `/v1/metrics`、`/v1/logs` 和 `/v1/traces`。入口密鑰和平台來源憑證要分開保存。範例另有來源 B、Collector 自身監控與 TLS 檔案設定，使用前請填妥或移除不使用的區段與引用。

對訂單 API 送出幾次正常請求，等一次匯出週期。到 **健康與遙測來源** 核對 **最近遙測** 是否更新，再到 **健康與穩定性** 查看請求數、HTTP 錯誤率與延遲。

下圖取自 Self 群組的 Vigiloom.Web。先用 **最近遙測** 確認資料是否持續更新，再對照 P95 延遲和同一時段的健康歷史。點開 **以表格查看資料** 可核對各時間點的數值。

![應用服務的 HTTP 錯誤率、最近遙測、P95 延遲圖與健康歷史](../images/service-health.jpg)

- **有遙測但健康未知**　查看健康檢查是否已啟用。若經過 NAT，請從 Observability 所在網路核對網址和允許的目標網段。送出 OTLP 不會自動完成健康回報。
- **健康正常但沒有請求統計**　先核對查詢時段、來源、服務名稱、環境和命名空間，再確認應用有匯出 HTTP 請求指標。只有日誌或追蹤時，請求統計可能仍為空。
- **更換來源**　在 **健康與遙測來源 → 重新連結遙測來源** 選未綁定的來源。既有歷史保留在原服務。

---

[設定應用主動回報](push-health.md) · [管理個人存取權杖與 OTLP 憑證](credentials.md)
