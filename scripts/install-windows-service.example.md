# Install Akeyless IIS Agent as a Windows Service (example)

Run **elevated** PowerShell on the IIS server after publishing `Akeyless.IIS.Agent`:

```powershell
$bin = "C:\Program Files\Akeyless\IIS-Agent\Akeyless.IIS.Agent.exe"
New-Service -Name AkeylessIISAgent -BinaryPathName "`"$bin`"" -StartupType Automatic `
  -DisplayName "Akeyless IIS Agent" `
  -Description "Local loopback proxy for Akeyless secret resolution on IIS hosts."
Start-Service AkeylessIISAgent
```

Use `New-Service` rather than `sc.exe create`: Windows PowerShell 5.1 drops the inner quotes when it calls `sc.exe`, which leaves an unquoted service path (a known privilege-escalation risk when the path contains spaces).

If you installed the service with an earlier version of this example, check the path and quote it if needed:

```powershell
$key = "HKLM:\SYSTEM\CurrentControlSet\Services\AkeylessIISAgent"
(Get-ItemProperty $key).ImagePath                          # must start with a double quote
Set-ItemProperty $key ImagePath "`"$bin`""
Restart-Service AkeylessIISAgent
```

- Copy `appsettings.json` next to the executable and set **`AkeylessAgent:AccessId`**, **`AccessKey`**, **`GatewayUrl`**, **`AllowedConfigurationRoots`**, and **`ListenUrl`** (must remain loopback, e.g. `http://127.0.0.1:17890`).
- To use cloud IAM, a certificate or Universal Identity instead of an access key, set **`AkeylessAgent:AccessType`**; see [Authentication methods](../src/Akeyless.IIS.Agent/README.md#authentication-methods).
- Alternatively, set environment variables on the service (for example `AkeylessAgent__AccessId`) so secrets are not stored in plain files.

Each IIS application pool should set **`AKEYLESS_AGENT_URL`** to the agent base URL (for example `http://127.0.0.1:17890`). Gateway credentials are **not** required on the app pool when using the agent.

Remove the service:

```powershell
sc.exe stop AkeylessIISAgent
sc.exe delete AkeylessIISAgent
```
