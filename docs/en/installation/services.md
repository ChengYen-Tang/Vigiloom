# Configure and start the services

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/services.md)

Set the following variables in each process's environment. Use `x-platform-env` and each service's `environment` section in the [release configuration](../../../docker/compose.yaml) as a reference. Standalone executables do not automatically load Compose's `.env` file.

| Setting | Single-host example |
| --- | --- |
| Listening address | Give each internal service its own `ASPNETCORE_URLS` value. For Web, use `http://127.0.0.1:5043`. |
| Databases | Use the suffixes in the [service table](databases.md). For example, `ConnectionStrings__Network` points to VigiloomNetwork. The shared `ConnectionStrings__Scheduling` points to Vigiloom. |
| Service addresses | Set `Services__Identity__Url=http://127.0.0.1:5054`. Repeat for `Resources`, `Network`, `Observability`, `Operations`, `Security`, and `Web` using their ports. Both `Host` and `HostMonitoring` point to port 5059. |
| Infrastructure | Set `ConnectionStrings__Garnet` to the cache host and port. Set `RabbitMQ__HostName`, `RabbitMQ__Port`, `RabbitMQ__VirtualHost`, `RabbitMQ__UserName`, and `RabbitMQ__Password`. |
| Persistent directories | Share `Vigiloom__DataProtection__KeyRingPath` across services. Web and Resources also share `Vigiloom__AgentPackages__CachePath`. Grant the relevant service accounts read and write access. |
| Initial setup | Set the same random `Vigiloom__SetupToken` on Web and Identity. You can generate it with `openssl rand -hex 32`. |
| Scheduling and instance identity | Set `Hangfire__Enabled=true` on Security. Give each instance a unique `Vigiloom__SelfTelemetry__InstanceId` such as `web-01` that stays the same across restarts. |

Check the service addresses and ports in the Gateway's `appsettings.json`. Set `Vigiloom__Gateway__SourceIdentityAddress=http://127.0.0.1:5057` on the Gateway. On the backends, set `Vigiloom__Gateway__TrustedProxies__0` to the actual source IP of the Gateway, `127.0.0.1` in this example.

For the HTTPS endpoint used in this guide, set `ASPNETCORE_URLS=http://127.0.0.1:5044` and `Vigiloom__Gateway__AutoCertificate=true` on the Gateway. Set `Vigiloom__Gateway__CertificatePath` to a persistent PFX file path and `Vigiloom__Gateway__CertificatePassword` to the certificate password.

Start Identity, Resources, Network, HostMonitoring, Observability, Operations and Security. Then start Web, [MCP](mcp.md) and Gateway. Use each service's extracted directory as its working directory. For example, run `./Vigiloom.Web` on Linux or `.\Vigiloom.Web.exe` on Windows from the Web directory. Keep each process running.

On the deployment host, open the [Gateway readiness check](http://127.0.0.1:5044/health/ready). A response of `Healthy` confirms that Gateway can reach the Web liveness endpoint. Open [initial setup](https://localhost:7043/account/setup) to create the administrator, then check the other services and dependencies in [Self](../administrator/self.md).

---

[Create the first administrator](setup.md)
