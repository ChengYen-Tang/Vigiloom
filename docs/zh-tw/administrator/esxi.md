# 監控 VMware ESXi 主機

[文件首頁](../README.md) › [管理員操作手冊](README.md) · [English](../../en/administrator/esxi.md)

Vigiloom 直接讀取單台 ESXi 主機的管理 API。主機不需要安裝 Agent。請使用主機本身的管理位址，vCenter 位址無法使用。

## 新增與測試

1. 確認 HostMonitoring 服務能連到 ESXi 的 HTTPS 443，並信任該主機的 TLS 憑證。主要目標必須符合憑證上的名稱或 IP。多個 HostMonitoring 實例都需要相同的連線與信任設定。
2. 以管理員登入，開啟 **設備與主機 → 新增設備**，選 **VMware ESXi**。已有 Ping 設備時可直接按 **編輯**。
3. 填寫設備名稱與主要目標，例如 `esx01.example.org`。只填 IP 或主機名稱。其他目標僅用於 Ping。
4. 輸入有讀取權限的 ESXi 帳密，按 **測試連線**。這一步會登入並讀取盤點資料。流量計數器和診斷日誌的權限要看實際採集結果。
5. 勾選 **啟用監控** 和所屬群組，按 **儲存**。第一次成功採集後，按 **查看** 進入主機頁。平台約每分鐘採集一次。

編輯時帳號和密碼都留空可沿用原帳密。變更管理位址或輪替密碼時，請重新輸入兩項。Web、Resources 與 HostMonitoring 必須共用並保存 Data Protection 金鑰。使用 Compose 時請一併備份金鑰目錄。

## 判讀畫面

- **Ping** 由網路監控服務量測。**ESXi API** 顯示直連結果。若 Ping 可達但 API 失敗，請依畫面提示檢查帳密、憑證或防火牆。查看 **最後採集** 時間，避免把已過期的快照當成即時狀態。
- **效能** 保留最近 24 小時的 CPU、記憶體和網卡流量樣本。Datastore 顯示最近容量，依主機回報區分本機與遠端。遠端空間可能出現在多台主機，不要跨主機加總。
- **主機盤點** 分列實體網卡和 VMkernel 介面。IP 通常在 VMkernel 上。流量請選單一介面查看，以免重複計算。
- **虛擬機器** 只顯示該主機最近一次完整的 VM 清單。遷移後兩台主機各自在成功採集時更新。採集失敗會保留上次清單並標示過期。若需要客體的歷史效能，請在客體內[安裝 Agent](agent.md)。
- **系統服務** 和 **日誌** 可讀取的內容取決於主機與權限。讀取日誌需要 [Global.Diagnostics](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.DiagnosticManager.html) 權限。每個支援的診斷來源最多顯示最新 100 行，更新時取代舊內容。某項無法讀取時，其他可用資料仍會顯示。

ESXi 的 Agent 管理、完整性與漏洞檢測停用。公開設備僅沿用公開 Ping 範圍。停用或封存後停止採集，永久刪除會清除專屬監控資料並保留操作稽核。
