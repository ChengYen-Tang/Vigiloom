# 設定應用主動回報

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/push-health.md)

[加入應用服務](application.md)時若選擇 **應用主動回報**，請讓受信任的回報程式依 **編輯健康檢查 → 間隔（秒）** 定期提交實際檢查結果。使用 **平台檢查 HTTP** 的服務可省略這項設定。

![健康與遙測視窗顯示應用主動回報已啟用及編輯健康檢查入口](../images/health-target.jpg)

若顯示 **已停用**，請先開啟 **編輯健康檢查**，勾選 **啟用健康檢查** 後儲存。

1. 從服務詳情網址 `/services/{serviceId}` 取得服務 ID。以管理員登入後，在同一瀏覽器開啟平台網址加上 `/api/v1/service-health/targets?serviceId={serviceId}`，將大括號與內容換成實際 ID。
2. 在回傳清單找到已啟用的主動回報目標（`enabled=true`、`mode=1`）。取該筆的 `id` 作為 `targetId`。若有多頁，可在網址加上 `&page=2` 查看下一頁。若有多個目標，核對 `instanceId`。
3. 在該應用的 **編輯健康檢查** 中按 **主動回報金鑰**，輸入管理員密碼，按 **產生新金鑰**，妥善保存只會顯示一次的金鑰。重新產生會使此應用所有回報程式的舊金鑰失效。回報程式透過 HTTPS 將下列請求送到 Gateway，請替換實際網址、識別碼、時間與狀態。下例的 `1` 代表健康。

```http
POST /api/v1/health-reports/{targetId} HTTP/1.1
Host: monitor.example:7043
Authorization: Bearer <主動回報金鑰>
Content-Type: application/json

{"reportId":"<本次回報的 UUID v7>","observedAt":"<本次檢查的 UTC 時間>","state":1}
```

`observedAt` 使用 ISO 8601 UTC 格式，例如 `2026-12-01T08:15:00Z`。每次新檢查產生新的 `reportId`，重送同一筆時沿用原值。`state` 可填 `1` 健康、`2` 降級、`3` 異常。收到 HTTP 204 表示平台已接受。健康狀態依設定的失敗與恢復門檻變更。若收到 404，請核對目標是否已啟用、金鑰是否屬於該應用，以及回報時間是否晚於前次檢查且未超前平台時間。

---

[傳送 OTLP 並驗證遙測](telemetry.md) · [管理個人存取權杖](credentials.md)
