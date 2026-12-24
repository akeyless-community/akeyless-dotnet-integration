# Akeyless IIS Agent

Runs on a Windows IIS host as a **Windows Service** (or `dotnet run` for development). Binds **only to loopback**; holds **Gateway** credentials and **cached** secret values so IIS worker processes do not need outbound access or API keys.

## Configuration

See `appsettings.json` section **`AkeylessAgent`**. Override with environment variables (`AkeylessAgent__GatewayUrl`, `AkeylessAgent__AccessId`, …).

**`AllowedConfigurationRoots`** must list full directory prefixes (for example `C:\\inetpub\\wwwroot`) before **`POST /api/v1/discover-and-resolve`** is permitted.

## Authentication methods

`AccessType` selects how the agent authenticates to the Gateway. Configurations without it keep using `access_key`. The auth method must already exist in Akeyless and be associated with a role that can read the secrets.

| `AccessType` | Required settings | Optional settings |
|--------------|-------------------|-------------------|
| `access_key` (default) | `AccessId`, `AccessKey` | |
| `aws_iam` | `AccessId` | |
| `azure_ad` | `AccessId` | `AzureObjectId` or `AzureClientId` (user-assigned identity), `AzureCloud` |
| `gcp` | `AccessId` | `GcpAudience` (default `akeyless.io`) |
| `cert` | `AccessId`, and `CertThumbprint` **or** `CertFile` + `CertKeyFile` | `CertStoreLocation` (default `LocalMachine`) |
| `universal_identity` | `UidToken` and `UidTokenFile` | `UidRotationMinutes` (default `15`), `AccessId` |

### Cloud IAM

No secret is configured; the agent uses the identity of the VM it runs on.

- **AWS:** the EC2 instance profile through IMDSv2, or `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY` / `AWS_SESSION_TOKEN` when set on the service. Commercial AWS regions only (requests are signed for the global STS endpoint).
- **Azure:** the VM's managed identity. Azure Arc machines are not supported.
- **GCP:** the VM's default service account.

```json
"AkeylessAgent": { "GatewayUrl": "https://gw.example.com", "AccessType": "aws_iam", "AccessId": "p-xxxx" }
```

### Certificate

The agent signs a one-time challenge, so the private key is never sent to the Gateway. RSA and ECDSA keys are supported. The certificate is loaded at each authentication, so a file renewed in place needs no restart; a renewed store certificate has a new thumbprint, which does.

- **Windows certificate store (recommended):** import into **Personal** (`LocalMachine\My`) and set `CertThumbprint`. The key can be non-exportable. A service account other than LocalSystem needs read access: `certlm.msc` → certificate → **All Tasks** → **Manage Private Keys**.
- **PEM files:** `CertFile` (leaf first, then any intermediates) and an unencrypted `CertKeyFile`. Restrict both to the service account.

```json
"AkeylessAgent": { "GatewayUrl": "https://gw.example.com", "AccessType": "cert", "AccessId": "p-xxxx", "CertThumbprint": "AB12..." }
```

### Universal Identity

The agent rotates the token at startup and every `UidRotationMinutes`, and keeps the current one in `UidTokenFile`.

- Set `UidRotationMinutes` well below the token TTL. If the agent is stopped for longer than the TTL, the token expires and a new one is needed.
- Give each server **its own token** (for example a child token). After a rotation the previous token stops working, so two agents cannot share one.
- `UidToken` is only the seed. To replace the token, set a new `UidToken` and restart.
- On Windows the file is encrypted with DPAPI for the service account. After changing the service account, delete the file and set a new `UidToken`.
- If another process rotates the token, set `UidRotationMinutes` to `0`; the agent then only reads `UidTokenFile`.

Create a folder only the service can use, so other users cannot replace the file (shown for LocalSystem):

```powershell
New-Item -ItemType Directory -Force C:\ProgramData\Akeyless\IIS-Agent
icacls C:\ProgramData\Akeyless\IIS-Agent /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"
```

```json
"AkeylessAgent": {
  "GatewayUrl": "https://gw.example.com",
  "AccessType": "universal_identity",
  "UidToken": "u-...",
  "UidTokenFile": "C:\\ProgramData\\Akeyless\\IIS-Agent\\uid-token"
}
```

## Endpoints

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/health` | **Liveness** — process is up (does not check Gateway). |
| GET | `/health/ready` | **Readiness** — authenticates to the Gateway with the configured `AccessType`. Returns HTTP **200** when healthy, **503** when unhealthy. Response includes `gateway` (`reachable`, `unreachable`, `auth_failed`, `missing_credentials`, `identity_unavailable` when the cloud metadata service gives no identity) and a safe `detail` string (no secrets). Result is cached briefly (~15s) to avoid Auth spam. |
| POST | `/api/v1/resolve` | Body: `{ "paths": ["/item/a"] }` → `{ "pathToValue": { ... } }`. |
| POST | `/api/v1/discover-and-resolve` | Body: `{ "configurationFilePath": "C:\\...\\web.config" }` → logical keys to values. |

Non-loopback clients receive **403**.

Example readiness responses:

```json
{ "status": "healthy", "role": "akeyless-iis-agent", "accessType": "access_key", "gateway": "reachable", "detail": "Gateway authentication succeeded." }
```

```json
{ "status": "unhealthy", "role": "akeyless-iis-agent", "accessType": "access_key", "gateway": "unreachable", "detail": "Gateway host could not be resolved (check GatewayUrl)." }
```
