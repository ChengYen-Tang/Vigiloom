# 建立第一位管理員

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/setup.md)

第一次開啟設定頁時，請先準備部署密鑰。下圖的「管理員帳號」和「密碼」用於日後登入 Vigiloom。

![建立管理員畫面，依序輸入設定密鑰、管理員帳號、密碼與確認密碼](../images/initial-setup.jpg)

1. 開啟 Gateway 的 `/account/setup`。輸入部署時設定的密鑰，Docker 使用 `.env` 裡的 `VIGILOOM_SETUP_TOKEN`，直接執行服務則使用 `Vigiloom__SetupToken`。
2. 填寫管理員帳號、密碼並再次確認密碼。完成後用這組帳密登入。若已有管理員，設定頁會轉往登入或平台頁面。
3. 移除首次設定密鑰，依照部署方式重啟 Web 與 Identity。
   - **Docker Hub**　移除 `compose.yaml` 中兩行 `Vigiloom__SetupToken`，再刪除 `.env` 的 `VIGILOOM_SETUP_TOKEN`。只刪除後者會套用範例預設值。執行 `docker compose up -d --no-deps --force-recreate vigiloom-identity vigiloom-web`。
   - **直接執行服務**　從 Web 和 Identity 移除 `Vigiloom__SetupToken` 環境變數並重啟兩個服務。
4. 重新登入，開啟 **平台管理 → 平台健康與排程**，再到 **監控總覽** 選擇 **Self**，確認平台服務開始回報。若列表空白，檢查各服務能否連到 Observability。

[Self](../administrator/self.md) 會回報健康狀態、依賴檢查結果、HTTP 請求指標與應用日誌。若要排查 DNS、連線或其他 ASP.NET Core 指標，可在相關服務設定 `Vigiloom__SelfTelemetry__DetailedMetrics=true` 並重啟該服務。

把使用者可連線的 Gateway 網址交給平台管理員，接著依[管理員操作手冊](../administrator/README.md)加入第一個監控對象。若要連接 AI 用戶端，請[驗證 MCP 服務](mcp.md)。
