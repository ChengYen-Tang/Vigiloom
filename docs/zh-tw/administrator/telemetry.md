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

對訂單 API 送出幾次正常請求，等一次匯出週期。到 **健康與遙測** 核對 **最近遙測** 是否更新，再到 **健康與穩定性** 查看請求數、HTTP 錯誤率與延遲。展開 P95 延遲圖下的 **以表格查看資料** 可核對各時間點的數值。

<a id="health-history"></a>

## 查看健康歷史與逐筆檢查

開啟 **應用服務 → 服務名稱 → 健康與穩定性**，在 **健康歷史** 選擇時段。預設為過去 1 小時，也可選 6、12、24 小時或 7 天。上方的 HTTP 統計和 P95 延遲圖固定顯示最近 30 分鐘。

![七天健康歷史，正常 84 小時，降級和異常共 42 小時，另有 42 小時狀態未知](../images/service-health.jpg)

圖中的 7 天共有 168 小時。先看 **資料涵蓋率**，再判讀 **可用率**。

| 指標 | 如何解讀這個範例 |
| --- | --- |
| 資料涵蓋率 75% | 有 126 小時狀態已知，灰色的 42 小時為未知。 |
| 可用率 66.67% | 已知的 126 小時中有 84 小時正常。未知時段不計入分母。 |
| 異常次數 1 | 黃色的降級緊接紅色的異常，中間沒有恢復，因此計為同一次。 |
| 累計異常時間 42:00:00 | 降級與異常的時間合計 42 小時。 |

若整段時間都未知，資料涵蓋率為 0%，另外三項顯示「—」。展開 **近期健康檢查** 可查看逐筆結果，每頁 50 筆，最新在前。翻頁時查詢終點固定，重新選取時段可查看最新紀錄。

管理員可在 **平台管理 → 應用觀測與保存 → 資料保存 → 健康歷史** 設定保存天數，預設 365 天。HTTP 探測、應用主動回報與健康狀態區間都套用此設定。修改天數後，按 **預覽變更** 核對受影響的資料筆數，再按 **確認變更**。

## 排查缺少的資料

- **有遙測但健康未知**　查看健康檢查是否已啟用。若經過 NAT，請從 Observability 所在網路核對網址和允許的目標網段。送出 OTLP 不會自動完成健康回報。
- **健康正常但沒有請求統計**　先核對查詢時段、服務名稱、環境和命名空間，再確認應用有匯出 HTTP 請求指標。只有日誌或追蹤時，請求統計可能仍為空。

## 限制遙測來源

管理員可到 **平台管理 → 應用觀測與保存 → 遙測接收**，或在平台管理搜尋 `OTLP`。預設為 **全部允許**。選 **自訂** 後，每列填入一個 IPv4、IPv6 位址或 CIDR 網段，例如 `192.0.2.15` 或 `2001:db8::/48`。至少保留一列有效設定，再按 **儲存**。切回全部允許時，系統保留上次儲存的清單。

請使用 Gateway 看到的來源位址。若經過 NAT 或 Collector，通常是出口 IP。若 Gateway 前還有反向代理，僅將會正確覆寫或附加來源位址的代理 IP 設為 Gateway 的 `Vigiloom:Gateway:TrustedProxies`，系統只取一層轉送。請勿直接對外開放 Observability。

每個 Gateway 快取設定最多 5 秒。外部 OTLP 寫入遭拒時回傳 403，無法取得有效設定時回傳 503。這不影響 Self 內部遙測，也不改變應用加入、主動健康回報或 HTTP 健康檢查的規則。

若要確認錯誤日誌是否入庫，請看[追查應用錯誤與例外](evidence.md)。

---

[設定應用主動回報](push-health.md) · [管理個人存取權杖](credentials.md)
