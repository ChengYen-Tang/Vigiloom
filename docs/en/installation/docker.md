# Download the Compose files and create .env

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-Hant/installation/docker.md)

## Download the configuration for your release

Open Bash on the deployment host. The commands below download just two files. This [Compose configuration](https://github.com/ChengYen-Tang/Vigiloom/blob/server-v0.1.0-preview.3/compose.yaml) starts SQL Server 2025 Developer, PostgreSQL, Temporal, RabbitMQ, Garnet, and Vigiloom for evaluation in an isolated environment.

```bash
mkdir vigiloom && cd vigiloom && (
  set -e
  mkdir -p packaging/server
  base=https://raw.githubusercontent.com/ChengYen-Tang/Vigiloom/server-v0.1.0-preview.3
  curl -fsSL "$base/compose.yaml" -o compose.yaml
  curl -fsSL "$base/packaging/server/compose-instance.sh" -o packaging/server/compose-instance.sh
)
```

If you already run SQL Server, you can use `vigiloom-deployment-0.1.0-preview.3.tar.gz` from the same release instead. Its `compose.microservices.yaml` expects you to create the external databases first. Follow the included `README.md` and `container.env.example` for that setup. The remaining Docker instructions use the `compose.yaml` downloaded above.

<a id="credentials"></a>

## Create the initial configuration

After both downloads finish, run the following once in the directory containing `compose.yaml`. It pins the preview version, binds HTTP to the local host, and enables automatic HTTPS certificate generation on the Gateway. The `latest` tag tracks stable releases only.

```bash
umask 077
(
  set -eC
  sql=$(openssl rand -hex 20)
  temporal=$(openssl rand -hex 24)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=0.1.0-preview.3
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_TEMPORAL_PASSWORD=$temporal
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

Keep `.env` private and out of Git. If the command reports that the file already exists, check whether it belongs to an existing deployment before proceeding. Generating new passwords in `.env` does not change the credentials stored by initialized databases or RabbitMQ.

---

[Start containers and check service health](start.md)
