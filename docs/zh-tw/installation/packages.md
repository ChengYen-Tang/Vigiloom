# 下載與驗證 Windows 或 Linux 服務包

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/packages.md)

開啟 [Server 發布頁](https://github.com/ChengYen-Tang/Vigiloom/releases) 的 **Assets**。選相同版本、相同作業系統的十一個服務包與各自的 `.sha256`。每個服務解壓到獨立目錄，保留相依檔案。`vigiloom-deployment-…` 提供部署範例，主程式在各服務自己的壓縮檔中。

在空白目錄執行符合主機系統的指令。以下會下載全部十一個套件及校驗檔，逐一驗證 SHA-256 後解壓。若已手動下載，略過迴圈裡的兩行下載指令即可。

## Linux x64

使用 Bash、curl、sha256sum 與 tar。

```bash
(
  set -e
  read -r -p "Server version (without server-v): " version
  [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || exit 1
  base="https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
  for service in migrator identity resources network observability operations host-monitoring security web mcp gateway; do
    file="vigiloom-$service-$version-linux-x64.tar.gz"
    curl -fsSLO "$base/$file"
    curl -fsSLO "$base/$file.sha256"
    sha256sum -c "$file.sha256"
    mkdir "$service"
    tar -xzf "$file" -C "$service"
  done
)
```

依[服務對照表](databases.md)確認各執行檔有執行權限。例如在下載目錄執行 `chmod +x gateway/Vigiloom.Gateway`。Linux 主機仍需提供 ICU 等系統相依程式庫。

## Windows x64

使用 PowerShell。

```powershell
$ErrorActionPreference = 'Stop'
$version = Read-Host 'Server version (without server-v)'
if ($version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') { throw 'Invalid Server version' }
$base = "https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
$services = 'migrator','identity','resources','network','observability','operations','host-monitoring','security','web','mcp','gateway'
foreach ($service in $services) {
    $file = "vigiloom-$service-$version-win-x64.zip"
    Invoke-WebRequest "$base/$file" -OutFile $file
    Invoke-WebRequest "$base/$file.sha256" -OutFile "$file.sha256"
    $expected = ((Get-Content "$file.sha256" -Raw).Trim() -split '\s+')[0]
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $expected) { throw "SHA-256 mismatch $file" }
    Expand-Archive -LiteralPath $file -DestinationPath $service
}
```

Windows 執行檔以 `.exe` 結尾。服務包已附 .NET 執行環境，使用 ReadyToRun（R2R）預先編譯。`Web.Client` 隨 `web` 一起部署。Docker 映像中的服務未啟用 R2R。

---

[準備基礎服務與初始化資料庫](databases.md)
