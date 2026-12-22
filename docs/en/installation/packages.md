# Download and verify Windows or Linux service packages

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/packages.md)

Open **Assets** on the [Server release page](https://github.com/ChengYen-Tang/Vigiloom/releases). Use all eleven packages for the same release and operating system, along with their `.sha256` files. Extract each service into its own directory and keep its dependencies together. The `vigiloom-deployment-…` archive contains deployment examples. Each service executable ships in its own archive.

Start in an empty directory and run the commands for your operating system. They download all eleven packages and their checksum files, verify each SHA-256 checksum, and extract the packages. If you downloaded the files manually, skip the two download commands inside the loop.

## Linux x64

Use Bash, curl, sha256sum, and tar.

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

Check that each executable in the [service table](databases.md) has execute permission. For example, run `chmod +x gateway/Vigiloom.Gateway` from the download directory. Linux hosts still need system libraries such as ICU.

## Windows x64

Use PowerShell.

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

Windows executable names end in `.exe`. The packages include the .NET runtime and use ReadyToRun (R2R) precompilation. The `web` package includes `Web.Client`. Docker images use service assemblies without R2R.

---

[Prepare infrastructure and initialize the databases](databases.md)
