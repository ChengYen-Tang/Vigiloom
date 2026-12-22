# 加入應用服務

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/application.md)

以「訂單 API」為例。健康檢查回答服務是否可用，OpenTelemetry 遙測則用來追查請求延遲與錯誤。兩者要分別設定與驗證。

## 加入應用服務

1. 以管理員登入，開啟 **應用服務 → 加入應用服務**。依下表填入應用身分。
2. 若平台能連到應用，選 **平台檢查 HTTP**，填入從 Observability 所在網路可連入的健康檢查網址。留空會先建立服務，之後可再新增檢查。若應用只能向外連線，可選 **應用主動回報**，並完成[主動回報設定](push-health.md)。
3. 按 **加入**，進入服務詳情。若提示健康檢查未儲存，按 **開啟服務 → 健康與遙測** 補設檢查。要加入群組，前往 **群組與成員 → 編輯群組 → 應用服務成員**。

| 畫面欄位 | 訂單 API 範例 | 如何核對 |
| --- | --- | --- |
| 顯示名稱 | 訂單 API | 平台上方便辨識的名稱 |
| 服務名稱 | `orders-api` | 對應 `service.name` |
| 部署環境 | `production` | 對應 `deployment.environment.name` |
| 命名空間 | 留空 | 若應用有送 `service.namespace`，填入相同值 |

按下 **加入** 就是允許收集。加入前送出的遙測不會補存。請確認服務名稱、部署環境與命名空間的組合可唯一識別這個應用。同一應用有多個實例時，三個欄位保持一致，各自填入不同的 `service.instance.id`。

![加入訂單 API，填入服務名稱、部署環境和健康檢查網址](../images/add-application.jpg)

## 檢查兩個方向的連線

- **應用送往平台**　讓應用或 Collector 將 [OTLP](telemetry.md) 送到 Gateway。若選擇主動健康回報，另用該應用的金鑰傳送檢查結果。
- **平台連到應用**　使用 HTTP 檢查時，請確認 Observability 能解析主機名稱，且解析出的 IP 位於允許的目標網段。圖中的網址是範例，請換成實際端點。NAT 出口 IP 和健康檢查位址可以不同。

管理員可在已登入的瀏覽器開啟 Gateway 的 `/api/v1/service-health/networks` 查看 HTTP 檢查允許的目的地。也可以用 [MCP](mcp.md) 的 `read_health_checks` 傳入 `{"get_health_networks":{}}`。若需調整，先核對既有清單與版本，再使用 `configure_health_checks` 的 `update_health_networks` 保留仍需要的項目並加入目標 IP 或 CIDR。這項設定與 Gateway 的 OTLP 來源清單分開。

---

[傳送 OTLP 並驗證遙測](telemetry.md) · [設定應用主動回報](push-health.md)
