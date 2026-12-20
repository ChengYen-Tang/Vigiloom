# Manage API and OTLP credentials

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/credentials.md)

## Allow another system to call the API

Open **Platform settings → API and OTLP credentials → Issue credential**. Enter a name describing the purpose and the number of days the credential should remain valid. For read-only access, leave **Allow writes** unchecked. Enter your administrator password, issue the credential, and deliver it securely to the intended system. When it is no longer needed, select **Revoke** and confirm. Revocation takes effect immediately.

## Rotate a Collector credential

Open **Platform settings → Collector and sources → Manage OTLP credentials**. Find the source and select **Rotate OTLP credential**. Update the corresponding Collector and any health reporters immediately. Confirm that **Latest telemetry** and health checks continue to update.

---

[Manage accounts and public access](accounts.md) · [Configure the Collector and verify telemetry](telemetry.md)
