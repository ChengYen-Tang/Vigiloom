# 管理 API 與 OTLP 憑證

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/credentials.md)

## 讓其他系統呼叫 API

前往 **平台管理 → API 與 OTLP 憑證 → 發行憑證**，填入用途名稱和有效天數。只需查詢時保持 **允許寫入** 未勾選。輸入管理員密碼後發行，將憑證交給對應系統。停止使用時按 **撤銷**，確認後立即失效。

## 更換 Collector 的來源憑證

從 **平台管理 → Collector 與來源 → 管理 OTLP 憑證** 找到來源，再選 **輪替 OTLP 憑證**。新憑證發行後，立即更新對應的 Collector 及主動回報程式，再確認 **最近遙測** 和健康檢查都持續更新。

---

[管理帳號與公開範圍](accounts.md) · [設定 Collector 並驗證遙測](telemetry.md)
