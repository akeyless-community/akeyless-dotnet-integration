<#
End-to-end check on a disposable Windows machine with IIS (used by CI): installs the agent as a Windows Service and
runs three ASP.NET sites in separate application pools against a stub Gateway. Changes the machine; run elevated.
#>
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\..\.."
$agentDir = 'C:\Program Files\Akeyless\IIS-Agent'
$service = 'AkeylessIISAgent'
$failures = 0

function Check($name, $actual, $pattern) {
    if ("$actual" -match $pattern) { Write-Host "PASS  $name" }
    else { Write-Host "FAIL  $name`n      expected: $pattern`n      actual:   $actual"; $script:failures++ }
}

function Get-Site($port, $query) {
    try { (Invoke-WebRequest -UseBasicParsing -TimeoutSec 90 "http://127.0.0.1:$port/probe.aspx?$query").Content }
    catch {
        $response = $_.Exception.Response
        if (-not $response) { throw }
        $body = (New-Object IO.StreamReader($response.GetResponseStream())).ReadToEnd()
        "HTTP $([int]$response.StatusCode) $body"
    }
}

Install-WindowsFeature Web-Server, Web-Asp-Net45 | Out-Null
Import-Module WebAdministration

dotnet publish "$root\src\Akeyless.IIS.Agent" -c Release -o $agentDir
if ($LASTEXITCODE) { throw 'publish failed' }
dotnet build "$root\src\Akeyless.Bootstrap.Net472" -c Release
if ($LASTEXITCODE) { throw 'build failed' }
$library = "$root\src\Akeyless.Bootstrap.Net472\bin\Release\net472"

# Stub Gateway: returns "value-of-<path>" for every requested path.
$gateway = Start-Job {
    $listener = New-Object Net.HttpListener
    $listener.Prefixes.Add('http://127.0.0.1:18080/')
    $listener.Start()
    while ($true) {
        $context = $listener.GetContext()
        $body = (New-Object IO.StreamReader($context.Request.InputStream)).ReadToEnd()
        if ($context.Request.Url.AbsolutePath -eq '/auth') { $result = @{ token = 't-stub' } }
        else {
            $result = @{}
            foreach ($name in ($body | ConvertFrom-Json).names) { $result[$name] = "value-of-$name" }
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes(($result | ConvertTo-Json -Compress))
        $context.Response.ContentType = 'application/json'
        $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        $context.Response.Close()
    }
}

# SiteC has no entry in Clients.
[xml]$redirects = Get-Content "$library\Akeyless.Bootstrap.Net472.dll.config"
$sites = @{ SiteA = 8081; SiteB = 8082; SiteC = 8083 }
foreach ($name in $sites.Keys) {
    $dir = "C:\inetpub\e2e\$name"
    New-Item -ItemType Directory -Force "$dir\bin" | Out-Null
    Copy-Item "$library\*.dll" "$dir\bin"
    Copy-Item "$PSScriptRoot\site\*" $dir
    @"
<?xml version="1.0"?>
<configuration>
  <appSettings><add key="ApiKey" value="akeyless:///$name/api-key" /></appSettings>
  <connectionStrings><add name="Default" connectionString="akeyless:///$name/sql" /></connectionStrings>
  <system.web>
    <customErrors mode="Off" />
    <httpRuntime targetFramework="4.7.2" />
    <compilation targetFramework="4.7.2"><assemblies>
      <add assembly="netstandard, Version=2.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51" />
    </assemblies></compilation>
  </system.web>
  $($redirects.configuration.runtime.OuterXml)
</configuration>
"@ | Set-Content "$dir\web.config" -Encoding UTF8
    New-WebAppPool $name | Out-Null
    Add-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Name '.' `
        -Filter "system.applicationHost/applicationPools/add[@name='$name']/environmentVariables" `
        -Value @{ name = 'AKEYLESS_AGENT_URL'; value = 'pipe://akeyless-iis-agent' }
    New-Website $name -Port $sites[$name] -PhysicalPath $dir -ApplicationPool $name | Out-Null
}

@{
    AkeylessAgent = @{
        GatewayUrl = 'http://127.0.0.1:18080'; AccessId = 'p-e2e'; AccessKey = 'e2e'
        AllowedConfigurationRoots = @('C:\inetpub\e2e')
        Clients = @(
            @{ Account = 'IIS APPPOOL\SiteA'; AllowedPaths = @('/SiteA/*') },
            @{ Account = 'IIS APPPOOL\SiteB'; AllowedPaths = @('/SiteB/*') })
    }
} | ConvertTo-Json -Depth 5 | Set-Content "$agentDir\appsettings.json" -Encoding UTF8

$bin = "$agentDir\Akeyless.IIS.Agent.exe"
New-Service -Name $service -BinaryPathName "`"$bin`"" -StartupType Automatic | Out-Null
Start-Service $service
for ($i = 0; $i -lt 30; $i++) {
    try { $ready = (Invoke-WebRequest -UseBasicParsing http://127.0.0.1:17890/health/ready).Content; break } catch { Start-Sleep 1 }
}
Check 'service is ready' $ready '"healthy"'

Check 'SiteA gets its secrets in ConfigurationManager' (Get-Site 8081 'cmd=config') '^value-of-/SiteA/api-key\|value-of-/SiteA/sql$'
Check 'SiteB gets its secrets in ConfigurationManager' (Get-Site 8082 'cmd=config') '^value-of-/SiteB/api-key\|value-of-/SiteB/sql$'
Check 'SiteB cannot read a cached secret of SiteA' (Get-Site 8082 'cmd=read&path=/SiteA/api-key') '^ERROR .*403.*SiteB is not allowed to read: /SiteA/api-key'
Check 'SiteB cannot use the web.config of SiteA' (Get-Site 8082 'cmd=discover&path=C:\inetpub\e2e\SiteA\web.config') '^ERROR .*403'
Check 'SiteA can use its own web.config' (Get-Site 8081 'cmd=discover&path=C:\inetpub\e2e\SiteA\web.config') 'value-of-/SiteA/api-key'
Check 'HTTP does not serve secrets' (Get-Site 8082 'cmd=http&path=/SiteA/api-key') '^403$'
Check 'HTTP does not serve the own secrets either' (Get-Site 8082 'cmd=http&path=/SiteB/api-key') '^403$'
Check 'SiteC without a rule does not start' (Get-Site 8083 'cmd=config') 'HTTP 500[\s\S]*SiteC is not allowed to read'

$log = (Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Akeyless IIS Agent' } | ForEach-Object Message) -join "`n"
Check 'Event Log records allowed reads' $log 'Allowed IIS APPPOOL\\SiteA: /SiteA/api-key'
Check 'Event Log records denied reads' $log 'Denied IIS APPPOOL\\SiteB: /SiteA/api-key'
Check 'Event Log has no secret values' ($log -match 'value-of-') '^False$'

# A site that takes over the pipe name while the agent is down must not be able to feed values to other sites.
Stop-Service $service
Check 'SiteB can open a pipe with the same name' (Get-Site 8082 'cmd=fake-agent') '^listening$'
Check 'SiteA rejects the fake agent' (Get-Site 8081 'cmd=read&path=/SiteA/api-key') '^ERROR .*owned by S-1-5-82-.*not trusted'
Get-Site 8082 'cmd=stop-fake-agent' | Out-Null
Start-Service $service
Start-Sleep 5
Check 'SiteA works again after a restart' (Get-Site 8081 'cmd=read&path=/SiteA/api-key') '^value-of-/SiteA/api-key$'

Stop-Job $gateway
if ($failures) {
    Write-Host "---- Event Log ----`n$log"
    throw "$failures check(s) failed"
}
