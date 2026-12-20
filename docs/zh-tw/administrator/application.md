# 加入應用服務

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/application.md)

以「訂單 API」為例。健康檢查回答服務是否可用，OpenTelemetry 遙測則用來追查請求延遲與錯誤。兩者要分別設定與驗證。

## 建立來源與服務

開啟 **平台管理 → Collector 與來源 → 新增來源**。輸入來源名稱，按 **發行憑證**。憑證只顯示一次，請透過密鑰管理工具交給負責 Collector 的人員。已有適用來源時可沿用。

![新增遙測來源，示範替訂單 API 正式環境命名並找到發行憑證按鈕](../images/collector-source.jpg)

1. 在 **應用服務 → 加入應用服務** 選擇剛才的遙測來源，依下表填入應用身分。
2. 若平台能連到應用，選 **平台檢查 HTTP**，填入從 Observability 所在網路可連入的健康檢查網址。留空會先建立服務，之後可再新增檢查。若應用只能向外連線，可選 **應用主動回報**，並完成[主動回報設定](push-health.md)。
3. 按 **加入**，進入服務詳情。若提示健康檢查未儲存，按 **開啟服務 → 健康與遙測來源** 補設檢查。要加入群組，前往 **群組與成員 → 編輯群組 → 應用服務成員**。

| 畫面欄位 | 訂單 API 範例 | 如何核對 |
| --- | --- | --- |
| 顯示名稱 | 訂單 API | 平台上方便辨識的名稱 |
| 服務名稱 | `orders-api` | 對應 `service.name` |
| 部署環境 | `production` | 對應 `deployment.environment.name` |
| 命名空間 | 留空 | 若應用有送 `service.namespace`，填入相同值 |

![加入應用服務表單，示範訂單 API 的服務名稱、部署環境與 HTTP 健康檢查網址](../images/add-application.jpg)

圖中的遙測來源尚未選取。請選擇對應的來源，並將範例網址換成實際的健康檢查網址，再按 **加入**。

---

[設定 Collector 並驗證遙測](telemetry.md) · [設定應用主動回報](push-health.md)
