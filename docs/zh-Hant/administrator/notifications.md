# 設定 LINE 通知

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/notifications.md)

1. 到 **平台管理 → 告警與 LINE 通知**，填入 LINE 頻道的 Channel access token 與 Channel secret，設定彙整秒數，勾選 **啟用 LINE 通知** 並儲存。
2. 在 LINE 頻道設定 Webhook，網址為可從外部連入的 Gateway HTTPS 網址加上 `/api/v1/line/webhook`。確認機器人已加入目標 LINE 群組。
3. 在 **接收群組** 確認群組名稱，啟用接收並儲存。按 **傳送測試**，再到 LINE 群組核對實際收到的訊息。畫面顯示排入派送時，仍需確認送達。

![LINE 頻道設定，可調整彙整秒數、輸入兩項頻道憑證及啟用通知](../images/line-settings.jpg)

---

[從事件時間線追查異常](events.md)
