#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Email,
    [ValidateNotNullOrEmpty()][string]$SiteName = 'Share',
    [ValidateNotNullOrEmpty()][string]$WinAcmePath = 'C:\win-acme',
    [switch]$AcceptAcmeTerms
)

$ErrorActionPreference = 'Stop'
if (-not $AcceptAcmeTerms) {
    throw 'Read https://letsencrypt.org/repository/ and rerun with -AcceptAcmeTerms to accept the certificate terms.'
}
if ($Email -notmatch '^[^\s@]+@[^\s@]+\.[^\s@]+$') { throw 'Provide a valid contact email address.' }
Import-Module WebAdministration
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$poolName = 'MailShare'
$domain = 'share.cn-sync.example.com'
$sitePath = 'C:\inetpub\Mailshare'
$dataPath = 'C:\inetpub\Mailshare\MailShareData'
$toolPath = [System.IO.Path]::GetFullPath($WinAcmePath)
$wacs = Join-Path $toolPath 'wacs.exe'
if (-not (Test-Path -LiteralPath $wacs -PathType Leaf)) {
    throw ('Cannot find ' + $wacs + '. Extract the complete win-acme ZIP there, or specify -WinAcmePath with its directory.')
}
$bindingInfo = '*:80:' + $domain

foreach ($file in @('web.config', 'Workmate.ShareServer.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $sitePath $file))) { throw ('Missing published file: ' + $file) }
}
foreach ($site in Get-Website) {
    foreach ($binding in $site.Bindings.Collection) {
        if ($site.Name -ne $siteName -and $binding.bindingInformation -match (':(80|443):' + [regex]::Escape($domain) + '$')) {
            throw ('The domain is already bound to another site: ' + $site.Name)
        }
    }
}
if (Test-Path ('IIS:\Sites\' + $siteName)) {
    $existing = Get-Item ('IIS:\Sites\' + $siteName)
    if ($existing.physicalPath.TrimEnd('\') -ne $sitePath) { throw ('Existing site uses another directory: ' + $existing.physicalPath) }
}
$configPath = Join-Path $sitePath 'appsettings.Production.json'
if (Test-Path -LiteralPath $configPath) {
    $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
    if (-not $config.Share -or $config.Share.PublicBaseUrl -notin @('https://share.cn-sync.example.com','https://share.cn-sync.example.com/') -or $config.Share.SqlitePath -notin @('C:/inetpub/Mailshare/MailShareData/shares.db','C:\inetpub\Mailshare\MailShareData\shares.db') -or $config.Share.UploadToken -notmatch '^[\x21-\x7e]{32,}$' -or $config.ConnectionStrings.ShareMySql) {
        throw 'Review existing appsettings.Production.json: site URL, SQLite path or upload token does not match.'
    }
}
Write-Host 'Checking DNS. Public TCP 80 and 443 must reach this server.'
try {
    Resolve-DnsName -Name $domain -Type A -ErrorAction Stop | Format-Table Name,Type,IPAddress -AutoSize
} catch {
    Write-Warning 'System DNS lookup failed. Checking public DNS without changing network settings.'
    Resolve-DnsName -Name $domain -Type A -Server '1.1.1.1' -ErrorAction Stop | Format-Table Name,Type,IPAddress -AutoSize
}
New-Item -ItemType Directory -Force -Path $dataPath | Out-Null
$pool = 'IIS:\AppPools\' + $poolName
if (-not (Test-Path $pool)) { New-WebAppPool -Name $poolName | Out-Null }
Set-ItemProperty $pool -Name managedRuntimeVersion -Value ''
Set-ItemProperty $pool -Name enable32BitAppOnWin64 -Value $false
Set-ItemProperty $pool -Name processModel.identityType -Value 4
if (-not (Test-Path ('IIS:\Sites\' + $siteName))) {
    New-Website -Name $siteName -PhysicalPath $sitePath -ApplicationPool $poolName -Port 80 -HostHeader $domain | Out-Null
} else {
    Set-ItemProperty ('IIS:\Sites\' + $siteName) -Name applicationPool -Value $poolName
    if (-not (Get-WebBinding -Name $siteName -Protocol http | Where-Object bindingInformation -eq $bindingInfo)) {
        New-WebBinding -Name $siteName -Protocol http -Port 80 -IPAddress '*' -HostHeader $domain
    }
}
& icacls.exe $sitePath /grant ('IIS AppPool\' + $poolName + ':(OI)(CI)RX') | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Website permission setup failed.' }
& icacls.exe $dataPath /grant ('IIS AppPool\' + $poolName + ':(OI)(CI)M') | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Database permission setup failed.' }

$filter = 'system.webServer/security/requestFiltering/hiddenSegments'
foreach ($segment in @('MailShareData','appsettings.Production.json','appsettings.json')) {
    $entry = Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter ($filter + "/add[@segment='" + $segment + "']")
    if (-not $entry) {
        Add-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter $filter -Name '.' -Value @{ segment = $segment }
    }
}
if (-not (Test-Path -LiteralPath $configPath)) {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $uploadToken = [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
    @{ Share = @{ PublicBaseUrl = 'https://' + $domain; UploadToken = $uploadToken; SqlitePath = (Join-Path $dataPath 'shares.db') } } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $configPath -Encoding UTF8
    Write-Host 'Created appsettings.Production.json. UploadToken is stored in that file.'
}
foreach ($port in @(80,443)) {
    $rule = 'MailShare-TCP-' + $port
    if (-not (Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name $rule -DisplayName $rule -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port | Out-Null
    }
}
if ((Get-WebAppPoolState -Name $poolName).Value -ne 'Started') { Start-WebAppPool -Name $poolName }
if ((Get-Website -Name $siteName).State -ne 'Started') { Start-Website -Name $siteName }
$siteId = (Get-Website -Name $siteName).Id

# HTTP.sys self-hosting validation shares port 80 with IIS.
# The IIS installation plugin maintains HTTPS bindings on renewal.
Write-Host 'Requesting certificate. Public TCP 80 must reach this server.'
Push-Location $toolPath
try {
    & $wacs --source manual --host $domain --validation selfhosting --store certificatestore --certificatestore My --installation iis --installationsiteid $siteId --emailaddress $Email --accepttos --friendlyname 'MailShare-share.cn-sync.example.com' --closeonfinish
    if ($LASTEXITCODE -ne 0) { throw 'Certificate request failed. Check DNS, IPv6, TCP 80 and C:\ProgramData\win-acme logs.' }
} finally { Pop-Location }
$ssl = Get-WebBinding -Name $siteName -Protocol https | Where-Object bindingInformation -match (':443:' + [regex]::Escape($domain) + '$')
if (-not $ssl -or -not $ssl.certificateHash) { throw 'HTTPS certificate binding was not created.' }
Restart-WebAppPool -Name $poolName
Write-Host 'IIS configured: https://share.cn-sync.example.com/health'
Write-Host ('Keep ' + $toolPath + ' and public TCP 80 available for automatic certificate renewal.')
try {
    Invoke-RestMethod -Uri 'https://share.cn-sync.example.com/health' -TimeoutSec 30 | Format-List
} catch {
    Write-Warning ('HTTPS health check failed: ' + $_.Exception.Message)
    Write-Warning 'Check IIS application errors and DNS. Certificate issuance may still have succeeded.'
}
