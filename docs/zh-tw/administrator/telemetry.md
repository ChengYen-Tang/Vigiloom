# 傳送 OTLP 並驗證遙測

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/telemetry.md)

請先[加入應用服務](application.md)。若要從應用直接傳送 OTLP/HTTP protobuf 到 Gateway，請在 SDK 設定下列環境變數。

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production,service.instance.id=orders-01
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp
```

每個實例請換成自己的 `service.instance.id`，例如第二個實例使用 `orders-02`。確認應用已啟用所需的 OpenTelemetry 匯出器。

SDK 會接上 `/v1/metrics`、`/v1/logs` 或 `/v1/traces`。平台不要求 OTLP 權杖。服務名稱等欄位只能比對應用身分，無法驗證傳送者，請限制只有可信任的來源能連到這些路徑。

若使用 [Collector](../../../deploy/collector/README.md)，請將 SDK 端點改為 Collector 入口，並在 Collector 將 `VIGILOOM_OTLP_ENDPOINT` 設為上述 Gateway 網址。範例中只有 SDK 到 Collector 之間使用入口密鑰。根目錄的 Compose 不會啟動外部 Collector。

對訂單 API 送出幾次正常請求，等一次匯出週期。到 **健康與遙測** 核對 **最近遙測** 是否更新，再到 **健康與穩定性** 查看請求數、HTTP 錯誤率與延遲。

下圖取自 Self 群組的 Vigiloom.Web。先用 **最近遙測** 確認資料是否持續更新，再對照 P95 延遲和同一時段的健康歷史。點開 **以表格查看資料** 可核對各時間點的數值。

![應用服務的 HTTP 錯誤率、最近遙測、P95 延遲圖與健康歷史](../images/service-health.jpg)

**健康歷史** 預設顯示過去 1 小時，可切換至 6、12、24 小時或 7 天。時間軸依狀態持續時間繪製。可用率為正常時間占已知狀態時間的比例，資料涵蓋率則是已知時間占整段查詢時間的比例。連續降級與異常計為一次，累計時間以「時：分：秒」顯示。整段狀態未知時，可用率、異常次數和時間顯示「—」。

展開 **近期健康檢查** 可查看逐筆結果，每頁 50 筆，最新在前。翻頁時查詢終點固定，重新選取範圍即可查看最新紀錄。HTTP 探測與主動回報都依後台 **健康歷史** 的天數保留，預設 365 天。上方 HTTP 統計與 P95 圖維持最近 30 分鐘。

- **有遙測但健康未知**　查看健康檢查是否已啟用。若經過 NAT，請從 Observability 所在網路核對網址和允許的目標網段。送出 OTLP 不會自動完成健康回報。
- **健康正常但沒有請求統計**　先核對查詢時段、服務名稱、環境和命名空間，再確認應用有匯出 HTTP 請求指標。只有日誌或追蹤時，請求統計可能仍為空。

## 限制遙測來源

管理員可到 **平台管理 → 應用觀測與保存 → 遙測接收**，或在平台管理搜尋 `OTLP`。預設為 **全部允許**。選 **自訂** 後，每列填入一個 IPv4、IPv6 位址或 CIDR 網段，例如 `192.0.2.15` 或 `2001:db8::/48`。至少保留一列有效設定，再按 **儲存**。切回全部允許時，系統保留上次儲存的清單。

請使用 Gateway 看到的來源位址。若經過 NAT 或 Collector，通常是出口 IP。若 Gateway 前還有反向代理，僅將會正確覆寫或附加來源位址的代理 IP 設為 Gateway 的 `Vigiloom:Gateway:TrustedProxies`，系統只取一層轉送。請勿直接對外開放 Observability。

每個 Gateway 快取設定最多 5 秒。外部 OTLP 寫入遭拒時回傳 403，無法取得有效設定時回傳 503。這不影響 Self 內部遙測，也不改變應用加入、主動健康回報或 HTTP 健康檢查的規則。

若要確認錯誤日誌是否入庫，請看[追查應用錯誤與例外](evidence.md)。

---

[設定應用主動回報](push-health.md) · [管理個人存取權杖](credentials.md)
