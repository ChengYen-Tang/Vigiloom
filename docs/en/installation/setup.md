# Create the first administrator

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/setup.md)

Have your deployment's setup key ready. The username and password you choose here are the credentials you will use to sign in to Vigiloom.

![Create an administrator form with fields for the setup key, administrator username, password, and password confirmation](../images/initial-setup.jpg)

1. Open `/account/setup` on the Gateway. Enter the **Setup key**. For Docker, use `VIGILOOM_SETUP_TOKEN` from `.env`. For standalone services, use `Vigiloom__SetupToken`.
2. Enter the **Administrator username**, type the password twice, and select **Create an administrator**. Sign in with the new credentials. If an administrator already exists, the setup page redirects you to sign-in or the console.
3. Remove the setup key and restart Web and Identity.
   - **Docker Hub.** Remove both `Vigiloom__SetupToken` entries in `compose.yaml`, then delete `VIGILOOM_SETUP_TOKEN` from `.env`. Removing only the latter activates the example default. Run `docker compose up -d --no-deps --force-recreate vigiloom-identity vigiloom-web`.
   - **Standalone services.** Remove the `Vigiloom__SetupToken` environment variable from Web and Identity and restart both services.
4. Sign in again. Open **Platform settings → Platform health and jobs**, then select **Self** in **Overview**. Check that Vigiloom services are reporting. If the list is empty, check connectivity from each service to Observability.

[Self](../administrator/self.md) reports service health, dependency checks, HTTP request metrics and application logs. To investigate DNS, connection, or other ASP.NET Core metrics, set `Vigiloom__SelfTelemetry__DetailedMetrics=true` on the relevant service and restart it.

Give the administrator a Gateway URL that users can reach. Follow the [administrator guide](../administrator/README.md) to start monitoring the first resource. For AI clients, [verify MCP connectivity](mcp.md).
