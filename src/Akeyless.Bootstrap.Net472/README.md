# .NET Framework 4.7.2 (IIS / ASP.NET)

Implements PRD-oriented behavior for **legacy IIS**: discover **`akeyless://`** references in **web.config** (through **`ConfigurationManager`**, including **`configSource`** files) and **environment variables**, then fetch from the **local agent** or **Gateway** and **enrich configuration at startup**.

## Package constraint

This project references **`akeyless` 2.20.1** ( **`netstandard2.0`** ), the last line compatible with **.NET Framework**. Newer **`akeyless` 5.x** packages target **`net6.0`** only.

## Binding redirects

The library's dependencies were built against different versions of a few assemblies. .NET Framework needs binding redirects for them, otherwise startup fails to load an assembly such as `System.Text.Json`.

- Building this project writes the exact redirects to **`Akeyless.Bootstrap.Net472.dll.config`** in the output folder. Merge its `<runtime>` section into your `web.config` (or `app.config`).
- ASP.NET reads redirects only from `web.config`, not from the `.dll.config` file in `bin`.
- If your application already uses a newer version of one of these assemblies, point its redirect to the version in your `bin` folder.

## Developer API

- **`AkeylessFrameworkBootstrapper.EnrichConfigurationAtStartup()`** — call once from **`Global.asax`** **`Application_Start`** (alias: **`LoadSecretsAtStartup()`**).
- After enrichment, application code uses **`ConfigurationManager`** as today, or a single static helper that delegates to **`AppConfiguration`** (`Get` / `TryGet` / `GetAppSetting` / `GetConnectionString`). No per-feature Akeyless branching.
- Read settings when they are used, or after the startup call. A value copied into a static field before enrichment, or before a refresh, is not updated.
- Runtime connection strings are read-only, so the library unlocks them through reflection for the update. If that is ever unavailable, it logs a warning and **`AppConfiguration`** still returns the secret.
- **`AkeylessConfig`** — obsolete alias of **`AppConfiguration`** for older samples.

## Environment variables

| Variable | Purpose |
|----------|---------|
| `AKEYLESS_AGENT_URL` | **Recommended:** local IIS agent base URL (no Gateway credentials on the app pool). |
| `AKEYLESS_GW_URL` | Gateway base URL (default `https://api.akeyless.io`) for direct mode. |
| `AKEYLESS_ACCESS_ID` / `AKEYLESS_ACCESS_KEY` | API-key authentication (direct mode only). |
| `AKEYLESS_SECRET_NAMES` | Optional list of paths if you are not using `akeyless://` references in XML/env. |
| `AKEYLESS_CACHE_TTL_SECONDS` | Optional; if **> 0**, periodically re-fetches and re-enriches configuration (rotation-friendly). |

## Configuration examples

See repository **`examples/net472/web.config.snippet.xml`**. Optional **`TRACE.example.config`** for routing **`AkeylessIntegrationLog`** to listeners (no secret values are written by the sample logger calls).

## Recycle behavior

IIS **app pool recycle** clears memory; **`Application_Start`** runs again and configuration is re-enriched.
