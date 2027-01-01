# Vigiloom 開發 Agent 指引

## 提交前審查

每次 commit 前，必須先由 Review Agent 獨立審查預計提交的完整變更，包含新增檔案。逐項確認審查意見，修正並驗證後再送複審。提交內容如有變動，須先確認 Review Agent 已看過最終版本。

Review Agent 每次審查都要依變更範圍逐項核對下列重點，並指出具體問題、影響及尚未驗證的風險。

1. **需求一致性**　對照已確認的需求與驗收條件，檢查 Git 變更有無遺漏、擅自擴充或改變既有行為。
2. **技術債**　檢查重複邏輯、過時程式碼、難以維護的分支及其他程式碼壞味道。
3. **架構品質**　確認責任邊界清楚、低耦合、高內聚，共用模組只承載確實需要共用的邏輯。
4. **檔案組織**　確認檔案依職責放在正確的專案與資料夾，namespace 與目錄一致，命名清楚，避免以過長檔名取代分類。
5. **效能最佳化**　檢查演算法、資料結構、時間與空間複雜度、記憶體配置及 I/O 成本。評估新語言特性、非同步與多執行緒是否確有助益，並確認並行安全。
6. **避免過度設計**　檢查新增的抽象、相依性與流程是否為目前需求所需，優先採用足以解決問題的簡單方案。
7. **資源生命週期**　檢查 HTTP、資料庫、串流及其他資源的建立、重用與釋放，涵蓋取消、逾時、例外與並行操作時的狀態隔離。
8. **測試完整性**　核對測試是否涵蓋主要流程、邊界、失敗情境及回歸風險，區分實際通過、略過與未執行的驗證。
9. **向下相容性**　檢查新舊版本混用時的 API、Agent 訊息、設定、持久化資料及待送佇列，確認升級與回滾時的行為符合需求。

## C# 型別宣告

新增或修改 C#、Razor 內的 C# 與測試時，變數一律明寫型別，禁止使用 `var`。這也適用於 `foreach`、`out`、`using`、`await using` 與解構宣告。

## CodeQL 警示處理

CodeQL 警示須先核對實際程式路徑、資料流、既有防護及影響，並由 Review Agent 獨立複審。確認為誤報時，使用者已授權直接將該警示標記為 `false positive`，並在警示內記錄具體判斷理由；不必為同類確認過的誤報再次請示。實際漏洞應修正與驗證，不因消除警示而削弱有效防護，也不整體停用規則或未經判斷批次忽略警示。

## HTTP 與資料庫資源生命週期

外部 HTTP 呼叫使用 `IHttpClientFactory` 或有明確理由、生命週期受控且可重用連線的等效做法；設定合理的逾時、取消與回應釋放，避免每次請求建立獨立連線集區。不得把使用者憑證或要求專屬狀態放進共用 handler／預設標頭；需用 Cookie 時評估 factory handler 的 CookieContainer 共用與輪替行為。

資料存取沿用既有的 `IDbContextFactory<TContext>` 註冊；每個操作建立並及時釋放 context，不跨並行操作共用，不將 context 保留於長生命週期服務。`DbContext` pooling 與底層 SQL 連線 pooling 是不同機制：是否啟用 context pool 先驗證 context／相依服務可安全重用、狀態完整重置與實際效益，不能為了 pooling 洩漏狀態或無條件改用 pooled factory。連線、交易和 reader 均須正確釋放，依需求驗證取消、失敗與並行情境。

## 已合併分支清理

PR 合併後，確認目標分支已包含變更，再清理由本次工作建立且沒有未合併提交的本機與遠端分支；先保護工作區現有修改，遠端刪除時確認分支未被更新。不刪除他人的分支或尚未完成的工作。

## Windows x86 驗收與發布

依使用者決定，Windows x86 的驗收以對應 Windows x64 驗收結果為依據，不額外執行 x86 測試；記錄結果時區分 x64 實測與依規則認定的 x86 結果。發布時仍須產生獨立的 Windows x86 Agent／Updater 套件。

## 識別碼與資料庫：先讀再做

新增或修改 entity、migration、API 識別碼、Agent 訊息或遙測接收以前，必須閱讀並遵循 [ADR-0001](docs/architecture/ADR-0001-identifiers-and-keys.md)。這是已採用的決策，不是自行選擇 generator 的參考清單。

- 可獨立管理資源：UUID v7 的 Guid Id／uniqueidentifier，nonclustered PK；另有 bigint IDENTITY RowId 作 unique clustered index。
- 高流量樣本／紀錄：bigint RowId clustered PK；資源 FK 是 Guid。純關聯表用已定義複合 key。
- 統一呼叫 Guid.CreateVersion7()；資源 Id 明確 ValueGeneratedNever，不依賴 EF／SQL 預設 GUID 生成，也不自換 Guid.NewGuid、NEWID、NEWSEQUENTIALID。
- RowId 不作公開或跨模組身分；歷史依 UTC 時間欄位查詢，不能靠 Guid 排序。
- 自有訊息／批次識別重送不變；OTel TraceId／SpanId／外部 instance ID 保留原格式。
- 以真實 SQL Server 驗證 schema、約束與索引；效能未量測前不宣稱 UUID v7 在 SQL Server 已解決順序寫入。
- 改政策需先提出理由與 ADR 修訂，不在產品程式裡靜默改鍵型別。

## HTTP 與資料庫資源管理

- HTTP 使用 `IHttpClientFactory` 管理 handler／連線生命週期；依用途設定逾時、取消及連線更新，正確釋放 response、stream 與其他持有資源。不為每次請求建立獨立連線池。
- EF Core 以 `IDbContextFactory<TContext>` 依操作建立並釋放 context，不跨並行操作共用。只有確認 context 無不安全的跨次使用狀態時才啟用 pooled factory；SQL 連線池和 EF context pool 是不同機制。
- 對涉及重用與並行的變更，驗證釋放及狀態隔離；涉及 SQL 實際連線或寫入時，以隔離的真實 SQL Server／LocalDB 補充驗證。

## 需求範圍與複雜度

所有需求均以使用者已確認的功能與行為為準，不自行增加產品功能、限制或操作流程，也不擅自縮減已確認的範圍。工程實作優先採用簡單、足以滿足實際需求的方式，避免為假設情境擴充系統或增加維護成本。確實需要變更產品需求時，先說明具體影響並與使用者確認。

## 既有工作邊界

使用者已於 2026-11-01 授權移除舊方案，建立全新 Solution、專案／測試骨架及相依關係。使用者已授權持續開發已討論且未明確擱置的產品需求，依看板前置條件安排，不必每完成一項需求就重新請求授權。
既定方向為 .NET 11／Blazor／Web API／EF Core 11＋SQL Server；完整需求與 Task 以 [Vigiloom Project](https://github.com/users/ChengYen-Tang/projects/5) 為準。

架構邊界先讀 [ADR-0002](docs/architecture/ADR-0002-modular-platform-and-hosts.md)：模組化中央平台、可分程序的 Web／Worker、獨立 Agent／Updater。Blazor 使用 Auto、按頁面啟用；瀏覽器元件在 Web.Client，只參考 Contracts，不引用後端模組或 EF。
測試專案一律 MSTest；目前使用範本的 MSTest 4.5.3／VSTest。共用設定在 tests/Directory.Build.props，套件版本在 Directory.Packages.props；不加入 xUnit／NUnit／TUnit，不建立假成功的佔位測試。

資料庫測試先讀 [開發／測試資料庫隔離規範](docs/architecture/development-and-test-databases.md)。Windows 本機開發與測試都用同一個 LocalDB instance（預設 MSSQLLocalDB），使用不同資料庫與連線設定；開發 DB 持續保留，測試每次建立唯一臨時 DB。成功／失敗均清理並驗證刪除；中止殘留由明確擁有權 manifest 補清。清理不得操作開發／正式 DB、刪除系統 DB，或停止／刪除共用 LocalDB instance；只可透過 master 管理連線處理自己登記的臨時 DB。純單元測試不連 DB；LocalDB／SQL Server 測試標記 Integration／Database。fixture 與補清方式見 tests/Vigiloom.Testing.SqlServer/README.md；正式 migration／schema 驗證仍由 REQ-02-T02 完成。

UI 依 REQ-55 採深石墨、青綠重點色的監控儀表，以群組作為主要操作範圍。做到各 UI 需求時，開發 Agent 依該需求透過 Product Design 設計與驗證，再以 Blazor 實作，沿用共用風格；不以全站原型完成為前置。
人工視覺驗證的隔離測試網站使用固定網址 `http://localhost:5043`：執行單一 Web 瀏覽器測試案例時設定 `VIGILOOM_VISUAL_QA=1`，同一時間只啟動一個固定 port 的測試網站。一般自動測試與 CI 不設定此變數，繼續使用動態 port 避免併行衝突。使用者已授權對本專案啟動的所有本機 port 使用瀏覽器與 DevTools，不因更換 port 再詢問。
設備／主機與應用服務各有獨立身分、欄位和狀態；服務不強制綁主機。選單含網路測速。LINE 在登入後由 Administrator 從設定頁管理。AI Agent 分析維持擱置。
