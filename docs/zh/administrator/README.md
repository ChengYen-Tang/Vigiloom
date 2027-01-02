# 管理員操作手冊

[文件首頁](../README.md) · [English](../../en/administrator/README.md)

還沒建立管理員帳號？請先[完成首次設定](../installation/setup.md)。

## 開始使用

- [登入與查看監控總覽](overview.md)
- [比較主機負載與服務穩定性](overview.md#triage)
- [檢查 Self 服務與依賴項目](self.md)
- [建立群組與管理成員](groups.md)
- [管理帳號與公開範圍](accounts.md)
- [管理個人存取權杖](credentials.md)
- [透過 MCP 連接 AI 用戶端](mcp.md)

## 設備與主機

- [新增 Ping 設備](ping.md)
- [監控 VMware ESXi 主機](esxi.md)
- [安裝 Agent 監控主機](agent.md)
- [檢查主機效能、程序與日誌](hosts.md)
- [查看個別網卡的流量與錯誤](hosts.md#traffic)
- [查高負載程序與監聽埠](hosts.md#runtime)
- [查看 Hyper-V 和 KVM 目前的虛擬機器](hosts.md#vms)
- [調整採集設定與更新單台主機](agent-settings.md)
- [管理套件與批量更新 Agent](agent-updates.md)
- [查漏洞與修補](security.md)
- [使用 YARA 檢查檔案](yara.md)
- [封存、恢復或永久刪除設備](archive.md)

## 應用服務

- [加入應用服務](application.md)
- [停止收集、封存、還原或永久刪除應用](application.md#manage)
- [查看健康歷史與逐筆檢查](telemetry.md#health-history)
- [傳送 OTLP 並驗證遙測](telemetry.md)
- [設定應用主動回報](push-health.md)
- [追查應用錯誤與例外](evidence.md)

## 網路與告警

- [查看網路測速與設定排程](speed.md)
- [從事件時間線追查異常](events.md)
- [設定 LINE 通知](notifications.md)
