#Requires -Version 5.1
<#
.SYNOPSIS
    自动抓取校园网 Dr.COM 登录门户与自助服务门户（零依赖、直连绕过代理）。
.DESCRIPTION
    1. 未登录状态下通过强制门户（Captive Portal）302 / HTML 跳转抓取登录门户 IP 与端口；
    2. 抓取门户 a41.js 的 epHTTPPort / jsVersion，并校验 /eportal/portal/page/loadConfig 协议参数；
    3. 扫描登录页外置脚本（pc.js 等）、常见自助端口（:8080, :8080/Self 等）、已有配置与本机 DNS 后缀，
       并通过 /login/ 指纹校验确认 Dr.COM 自助服务后台地址；
    4. 默认只读展示结果与 config.json 片段；传入 -Apply 时自动备份并写入 config.json。
#>
[CmdletBinding()]
param(
    [string]$PortalHint = '',
    [string]$SelfServiceHint = '',
    [string]$ConfigPath = '',
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
try {
    [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
} catch { }

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $ConfigPath) {
    $ConfigPath = Join-Path $ScriptDir 'config.json'
}
$ConfigPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigPath)

function New-DirectHttpClient {
    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    $client = New-Object System.Net.Http.HttpClient($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(4)
    $client.MaxResponseContentBufferSize = 2MB
    return $client
}

function Parse-HostPort([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return @{ Host = ''; Port = $null } }
    $s = $Raw.Trim()
    if ($s -notmatch '^https?://') { $s = "http://$s" }
    try {
        $uri = [Uri]$s
        if (-not [string]::IsNullOrWhiteSpace($uri.Host)) {
            $p = if ($uri.IsDefaultPort) { $null } else { [int]$uri.Port }
            return @{ Host = $uri.Host; Port = $p }
        }
    } catch { }
    return @{ Host = ''; Port = $null }
}

function Normalize-SelfBaseUrl([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return '' }
    $s = $Raw.Trim().Replace('\/', '/')
    if ($s -notmatch '^https?://') {
        if ($s.Contains('://')) { return '' }
        $s = "http://$s"
    }
    try {
        $uri = [Uri]$s
        if ($uri.Scheme -notin @('http', 'https')) { return '' }
        if ([string]::IsNullOrWhiteSpace($uri.Host)) { return '' }
        $path = $uri.AbsolutePath.TrimEnd('/')
        foreach ($suf in @('/login/verify', '/login', '/dashboard')) {
            if ($path.EndsWith($suf, [System.StringComparison]::OrdinalIgnoreCase)) {
                $path = $path.Substring(0, $path.Length - $suf.Length)
                break
            }
        }
        $portPart = if ($uri.IsDefaultPort) { '' } else { ":$($uri.Port)" }
        return "$($uri.Scheme)://$($uri.Host)$portPart$path"
    } catch {
        return ''
    }
}

function Test-IgnoredHost([string]$HostName) {
    if ([string]::IsNullOrWhiteSpace($HostName)) { return $true }
    $h = $HostName.Trim()
    if ($h.StartsWith('[') -and $h.EndsWith(']') -and $h.Length -gt 2) {
        $h = $h.Substring(1, $h.Length - 2)
    }
    $trimmed = $h.TrimEnd('.').ToLowerInvariant()
    if (-not $trimmed) { return $true }
    if (@('localhost', 'www.w3.org', 'w3.org') -contains $trimmed -or $trimmed.EndsWith('.localhost')) {
        return $true
    }
    $ip = $null
    if ([System.Net.IPAddress]::TryParse($trimmed, [ref]$ip)) {
        if ($ip.IsIPv4MappedToIPv6) { $ip = $ip.MapToIPv4() }
        if ([System.Net.IPAddress]::IsLoopback($ip) -or
            $ip.Equals([System.Net.IPAddress]::Any) -or
            $ip.Equals([System.Net.IPAddress]::IPv6Any) -or
            $ip.Equals([System.Net.IPAddress]::IPv6Loopback) -or
            $ip.Equals([System.Net.IPAddress]::IPv6None) -or
            $ip.IsIPv6LinkLocal) {
            return $true
        }
        $bytes = $ip.GetAddressBytes()
        if ($ip.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork) {
            if ($bytes[0] -eq 127 -or $bytes[0] -eq 0) { return $true }
            if ($bytes[0] -eq 169 -and $bytes[1] -eq 254) { return $true }
        } elseif ($ip.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6) {
            if ($bytes[0] -eq 0xFE -and (($bytes[1] -band 0xC0) -eq 0x80)) { return $true }
        }
    }
    return $false
}

function Resolve-SameHostScriptUrl([string]$BaseUrl, [string]$ExpectedHost, [string]$ScriptPath) {
    if ([string]::IsNullOrWhiteSpace($ScriptPath)) { return '' }
    try {
        $baseUri = [Uri]($BaseUrl.TrimEnd('/') + '/')
        $p = $ScriptPath.Trim()
        $resolved = $null
        if ($p.StartsWith('//')) {
            if (-not [Uri]::TryCreate("$($baseUri.Scheme):$p", [System.UriKind]::Absolute, [ref]$resolved)) { return '' }
        } elseif ($p.Contains('://')) {
            if (-not [Uri]::TryCreate($p, [System.UriKind]::Absolute, [ref]$resolved)) { return '' }
        } else {
            if (-not [Uri]::TryCreate($baseUri, $p, [ref]$resolved)) { return '' }
        }
        if ($resolved.Scheme -notin @('http', 'https')) { return '' }
        if ($baseUri.Scheme -ieq 'https' -and $resolved.Scheme -ieq 'http') { return '' }
        if ($resolved.Host.Trim('[', ']') -ine $ExpectedHost.Trim('[', ']')) { return '' }
        if (Test-IgnoredHost $resolved.Host) { return '' }
        return $resolved.ToString()
    } catch {
        return ''
    }
}

function ConvertTo-SafeInt($Value, [int]$DefaultValue = 0) {
    if ($null -eq $Value) { return $DefaultValue }
    $parsed = 0
    if ([int]::TryParse(([string]$Value).Trim(), [System.Globalization.NumberStyles]::Integer, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
        return $parsed
    }
    return $DefaultValue
}

function Try-GetResponse([System.Net.Http.HttpClient]$Client, [string]$Url) {
    $resp = $null
    try {
        $resp = $Client.GetAsync($Url).GetAwaiter().GetResult()
        $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $loc = if ($resp.Headers.Location) { $resp.Headers.Location.ToString() } else { '' }
        return @{
            Ok = $true
            Status = [int]$resp.StatusCode
            Location = $loc
            Body = $body
        }
    } catch {
        return @{ Ok = $false; Status = 0; Location = ''; Body = '' }
    } finally {
        if ($null -ne $resp) {
            try { $resp.Dispose() } catch { }
        }
    }
}

function Extract-HtmlRedirect([string]$Html) {
    if ([string]::IsNullOrWhiteSpace($Html)) { return '' }
    $m1 = [regex]::Match($Html, '<meta[^>]+http-equiv\s*=\s*["'']?refresh["'']?[^>]+content\s*=\s*["''][^"'']*url\s*=\s*([^"''\s>]+)', 'IgnoreCase')
    if ($m1.Success) { return $m1.Groups[1].Value.Trim() }
    $m2 = [regex]::Match($Html, '(?:location(?:\.href)?|window\.location|top\.location)\s*=\s*["'']([^"'']+)["'']', 'IgnoreCase')
    if ($m2.Success) { return $m2.Groups[1].Value.Trim() }
    return ''
}

function Extract-UrlsFromText([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return @() }
    $norm = $Text.Replace('\/', '/')
    return [regex]::Matches($norm, 'https?://[A-Za-z0-9.\-:]+(?:/[^\s"''<>\\)]*)?', 'IgnoreCase') |
        ForEach-Object { $_.Value } |
        Select-Object -Unique
}

function Unwrap-Jsonp([string]$Body) {
    $m = [regex]::Match($Body, '^\s*[A-Za-z_$][\w$]*\s*\((\{.*\})\)\s*;?\s*$', [System.Text.RegularExpressions.RegexOptions]::Singleline)
    if ($m.Success) { return $m.Groups[1].Value }
    return $Body
}

function Test-SelfServiceUrl([System.Net.Http.HttpClient]$Client, [string]$BaseUrl) {
    $bases = New-Object System.Collections.Generic.List[string]
    $bases.Add($BaseUrl.TrimEnd('/'))
    if (-not $BaseUrl.EndsWith('/Self', [System.StringComparison]::OrdinalIgnoreCase)) {
        $bases.Add($BaseUrl.TrimEnd('/') + '/Self')
    }

    foreach ($b in $bases) {
        $res = Try-GetResponse $Client "$b/login/"
        if ($res.Ok -and $res.Status -eq 200) {
            $html = $res.Body
            if ($html -match 'checkcode' -and ($html -match '/login/verify' -or $html -match 'randomCode' -or $html -match 'randomDiv')) {
                return $b
            }
        }
    }
    return ''
}

$existingCfg = $null
if (Test-Path -LiteralPath $ConfigPath) {
    try {
        $existingCfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Write-Host "[WARN] 读取现有配置失败，将忽略：$ConfigPath" -ForegroundColor Yellow
    }
}

$client = New-DirectHttpClient
try {
    Write-Host '=== CampusNet 校园网门户自动抓取（直连绕过代理） ===' -ForegroundColor Cyan

    $candidates = New-Object System.Collections.Generic.List[object]
    $seenHosts = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $addHost = {
        param([string]$Raw, [string]$Source)
        $hp = Parse-HostPort $Raw
        if (-not [string]::IsNullOrWhiteSpace($hp.Host) -and -not (Test-IgnoredHost $hp.Host)) {
            if ($seenHosts.Add($hp.Host)) {
                $candidates.Add([pscustomobject]@{ Host = $hp.Host; HintPort = $hp.Port; Source = $Source })
            }
        }
    }

    if ($PortalHint) { & $addHost $PortalHint '手动输入' }

    # 1. 强制门户探测
    $probes = @(
        'http://connect.rom.miui.com/generate_204',
        'http://www.msftconnecttest.com/connecttest.txt',
        'http://1.1.1.1/',
        'http://www.baidu.com'
    )
    $anyOnline = $false
    $captiveHit = $false
    foreach ($pUrl in $probes) {
        $r = Try-GetResponse $client $pUrl
        if (-not $r.Ok) { continue }
        if ($r.Status -eq 204) {
            $anyOnline = $true
            break
        }
        $redir = ''
        if ($r.Location) {
            try {
                $origUri = [Uri]$pUrl
                $locUri = if ($r.Location -match '^https?://') { [Uri]$r.Location } else { [Uri]::new($origUri, $r.Location) }
                if ($origUri.Host -ieq $locUri.Host -and $origUri.Scheme -ieq 'http' -and $locUri.Scheme -ieq 'https') {
                    $anyOnline = $true
                    continue
                }
                $redir = $locUri.ToString()
            } catch {
                continue
            }
        } elseif ($r.Status -eq 200) {
            $redir = Extract-HtmlRedirect $r.Body
            if (-not $redir) {
                if ($pUrl -match 'connecttest\.txt') {
                    if ($r.Body.Trim() -ceq 'Microsoft Connect Test') {
                        $anyOnline = $true
                        break
                    }
                } else {
                    $anyOnline = $true
                }
            }
        }
        if ($redir) {
            $captiveHit = $true
            $safeRedir = $redir
            try {
                $ru = [Uri]$redir
                $safeRedir = $ru.GetLeftPart([System.UriPartial]::Path)
            } catch {
                $safeRedir = ($redir -split '[?#]')[0]
            }
            Write-Host "  [命中] 强制门户劫持跳转 -> $safeRedir" -ForegroundColor Green
            & $addHost $redir '强制门户跳转'
            break
        }
    }

    if (-not $captiveHit -and $anyOnline) {
        Write-Host '  [提示] 当前网络已在线，无法通过外网跳转抓新门户；将验证现有配置与本机网关。' -ForegroundColor Yellow
    }

    if ($existingCfg -and $existingCfg.portal_host) {
        & $addHost ([string]$existingCfg.portal_host) '现有 config.json'
    }

    # 补充本机默认网关
    try {
        [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
            Where-Object { $_.OperationalStatus -eq 'Up' -and $_.NetworkInterfaceType -notin @('Loopback', 'Tunnel') } |
            ForEach-Object {
                $_.GetIPProperties().GatewayAddresses | ForEach-Object {
                    if ($_.Address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork) {
                        $gwIp = $_.Address.ToString()
                        if ($gwIp -ne '0.0.0.0') { & $addHost $gwIp '本机默认网关' }
                    }
                }
            }
    } catch { }

    # 2. 验证 Dr.COM ePortal 登录门户
    $portalFound = $false
    $foundHost = ''
    $existingPort = ConvertTo-SafeInt $(if ($existingCfg) { $existingCfg.portal_port } else { $null }) 801
    if ($existingPort -le 0 -or $existingPort -gt 65535) { $existingPort = 801 }
    $foundPort = $existingPort
    $foundJsVersion = '4.1.3'
    $warnings = New-Object System.Collections.Generic.List[string]
    $extractedUrls = New-Object System.Collections.Generic.List[string]

    foreach ($cand in $candidates) {
        $h = $cand.Host
        $a41Port = $null
        $candJsVersion = '4.1.3'
        $candUrls = New-Object System.Collections.Generic.List[string]
        $rootRes = Try-GetResponse $client "http://$h/"
        if ($rootRes.Ok -and $rootRes.Status -eq 200) {
            foreach ($u in (Extract-UrlsFromText $rootRes.Body)) { $candUrls.Add($u) }
            $a41Match = [regex]::Match($rootRes.Body, 'src\s*=\s*["'']([^"'']*a4[01]\.js[^"'']*)["'']', 'IgnoreCase')
            $a41Path = if ($a41Match.Success) { $a41Match.Groups[1].Value } else { '/a41.js' }
            $a41Url = Resolve-SameHostScriptUrl "http://$h" $h $a41Path
            if ($a41Url) {
                $a41Res = Try-GetResponse $client $a41Url
                if ($a41Res.Ok -and $a41Res.Status -eq 200) {
                    $pm = [regex]::Match($a41Res.Body, 'epHTTPPort\s*=\s*(\d+)', 'IgnoreCase')
                    if ($pm.Success) {
                        $parsedPort = ConvertTo-SafeInt $pm.Groups[1].Value 0
                        if ($parsedPort -gt 0 -and $parsedPort -le 65535) { $a41Port = $parsedPort }
                    }
                    $jm = [regex]::Match($a41Res.Body, 'jsVersion\s*[:=][^;\r\n]{0,80}?[''"](\d+\.\d+(?:\.\d+)*)[''"]', 'IgnoreCase')
                    if ($jm.Success) { $candJsVersion = $jm.Groups[1].Value }
                    foreach ($u in (Extract-UrlsFromText $a41Res.Body)) { $candUrls.Add($u) }
                }
            }
        }

        $ports = New-Object System.Collections.Generic.List[int]
        foreach ($p in @($cand.HintPort, $a41Port, $existingPort, 801, 80, 8080, 802)) {
            $pi = ConvertTo-SafeInt $p 0
            if ($pi -gt 0 -and $pi -le 65535 -and -not $ports.Contains($pi)) {
                $ports.Add($pi)
            }
        }

        foreach ($p in $ports) {
            $lcUrl = "http://${h}:${p}/eportal/portal/page/loadConfig?program_index=&wlan_vlan_id=0"
            $lcRes = Try-GetResponse $client $lcUrl
            if (-not $lcRes.Ok -or $lcRes.Status -ne 200) { continue }
            try {
                $json = (Unwrap-Jsonp $lcRes.Body) | ConvertFrom-Json
                $obj = if ($json -and $json.data) { $json.data } else { $json }
                if (-not $obj -or ($null -eq $obj.login_method -and -not $obj.program_index -and -not $obj.page_index)) { continue }

                $portalFound = $true
                $foundHost = $h
                $foundPort = $p
                $foundJsVersion = $candJsVersion
                $loginMethod = ConvertTo-SafeInt $obj.login_method 0
                $enMd5 = ConvertTo-SafeInt $obj.en_md5 0
                $acctPrefix = ConvertTo-SafeInt $obj.account_prefix 0
                if ($loginMethod -ne 1) { $warnings.Add("login_method=$loginMethod（本客户端按 1 实现）") }
                if ($enMd5 -ne 0) { $warnings.Add("en_md5=$enMd5（要求密码 MD5 加密）") }
                if ($acctPrefix -ne 0) { $warnings.Add("account_prefix=$acctPrefix（要求账号加 ,0, 前缀）") }

                foreach ($link in @($obj.redirect_url, $obj.redirect_link, $obj.reback_link)) {
                    if ($link) { $candUrls.Add(([string]$link).Replace('\/', '/')) }
                }

                if ($obj.program_index -and $obj.page_index) {
                    $escProg = [Uri]::EscapeDataString(([string]$obj.program_index).Trim())
                    $escPage = [Uri]::EscapeDataString(([string]$obj.page_index).Trim())
                    foreach ($jsName in @('pc.js', 'pc_1.js', 'pc_3.js')) {
                        $extUrl = "http://${h}:${p}/eportal/extern/$escProg/$escPage/$jsName"
                        $extRes = Try-GetResponse $client $extUrl
                        if ($extRes.Ok -and $extRes.Status -eq 200) {
                            foreach ($u in (Extract-UrlsFromText $extRes.Body)) { $candUrls.Add($u) }
                        }
                    }
                }
                foreach ($u in $candUrls) { $extractedUrls.Add($u) }
                Write-Host "  [OK] 登录门户: ${foundHost}:${foundPort}（来源：$($cand.Source)，jsVersion=$foundJsVersion）" -ForegroundColor Green
                break
            } catch { }
        }
        if ($portalFound) { break }
    }

    if (-not $portalFound) {
        Write-Host '  [--] 未探测到 Dr.COM 登录门户（如当前已在线，可先注销再运行，或传 -PortalHint <IP>）。' -ForegroundColor Yellow
    } elseif ($warnings.Count -eq 0) {
        Write-Host '  [OK] 协议兼容: login_method=1, en_md5=0, account_prefix=0' -ForegroundColor Green
    } else {
        Write-Host ("  [WARN] 协议提示: " + ($warnings -join '；')) -ForegroundColor Yellow
    }

    # 3. 探测并指纹验证自助服务后台
    $selfCands = New-Object System.Collections.Generic.List[object]
    $seenSelf = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $addSelf = {
        param([string]$RawUrl, [string]$Source)
        $norm = Normalize-SelfBaseUrl $RawUrl
        if (-not $norm) { return $false }
        try {
            $u = [Uri]$norm
            if (Test-IgnoredHost $u.Host) { return $false }
            if ($seenSelf.Add($norm)) {
                $selfCands.Add([pscustomobject]@{ Url = $norm; Source = $Source })
                return $true
            }
        } catch { }
        return $false
    }

    if ($SelfServiceHint) { $null = & $addSelf $SelfServiceHint '手动输入' }
    if ($existingCfg -and $existingCfg.self_service_url) {
        $null = & $addSelf ([string]$existingCfg.self_service_url) '现有 config.json'
    }
    if ($portalFound) {
        $null = & $addSelf "http://${foundHost}:8080" '门户同主机 :8080'
        $null = & $addSelf "http://${foundHost}:8080/Self" '门户同主机 :8080/Self'
        $null = & $addSelf "http://${foundHost}:8800" '门户同主机 :8800'
        $null = & $addSelf "http://${foundHost}:8081" '门户同主机 :8081'
    }
    $addedScraped = 0
    foreach ($u in $extractedUrls) {
        if ($addedScraped -ge 15) { break }
        if (& $addSelf $u '登录页脚本提取') { $addedScraped++ }
    }
    try {
        [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
            Where-Object { $_.OperationalStatus -eq 'Up' } |
            ForEach-Object {
                $suf = ($_.GetIPProperties().DnsSuffix + '').Trim().Trim('.')
                if ($suf -and $suf.Contains('.')) {
                    $null = & $addSelf "http://self.$suf" "DNS 后缀 ($suf)"
                    $null = & $addSelf "http://zizhu.$suf" "DNS 后缀 ($suf)"
                    $null = & $addSelf "http://service.$suf" "DNS 后缀 ($suf)"
                }
            }
    } catch { }

    $selfFound = $false
    $selfUrl = ''
    foreach ($sc in $selfCands) {
        $verified = Test-SelfServiceUrl $client $sc.Url
        if ($verified) {
            $selfFound = $true
            $selfUrl = $verified
            Write-Host "  [OK] 自助服务: $selfUrl（来源：$($sc.Source)）" -ForegroundColor Green
            break
        }
    }
    if (-not $selfFound) {
        Write-Host '  [--] 未自动探测到自助服务后台（可传 -SelfServiceHint <网址> 校验）。' -ForegroundColor Yellow
    }

    Write-Host ''
    Write-Host '建议配置片段：' -ForegroundColor Cyan
    $outSnippet = [ordered]@{
        portal_host = if ($portalFound) { $foundHost } elseif ($existingCfg) { [string]$existingCfg.portal_host } else { '' }
        portal_port = $foundPort
        js_version = $foundJsVersion
        self_service_url = if ($selfFound) { $selfUrl } elseif ($existingCfg) { [string]$existingCfg.self_service_url } else { '' }
    }
    Write-Host ($outSnippet | ConvertTo-Json)

    function Set-JsonProp($Obj, [string]$Name, $Value) {
        if ($null -eq $Obj.PSObject.Properties[$Name]) {
            $Obj | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force
        } else {
            $Obj.$Name = $Value
        }
    }

    if ($Apply) {
        if (-not $portalFound -and -not $selfFound) {
            Write-Host '[WARN] 未探测到登录门户或自助服务后台，跳过写入 config.json。' -ForegroundColor Yellow
        } else {
            $bak = "$ConfigPath.bak"
            $backedUp = $false
            if (Test-Path -LiteralPath $ConfigPath) {
                $cfgObj = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($null -eq $cfgObj) { $cfgObj = [pscustomobject]@{} }
                Copy-Item -LiteralPath $ConfigPath -Destination $bak -Force
                $backedUp = $true
            } else {
                $cfgObj = [pscustomobject]@{}
            }
            if ($portalFound) {
                Set-JsonProp $cfgObj 'portal_host' $foundHost
                Set-JsonProp $cfgObj 'portal_port' $foundPort
                Set-JsonProp $cfgObj 'js_version' $foundJsVersion
            }
            if ($selfFound) {
                Set-JsonProp $cfgObj 'self_service_url' $selfUrl
            }
            $cfgDir = Split-Path -Parent $ConfigPath
            if ($cfgDir -and -not (Test-Path -LiteralPath $cfgDir)) {
                New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null
            }
            $jsonOut = $cfgObj | ConvertTo-Json -Depth 10
            $tmpPath = "$ConfigPath.$([System.IO.Path]::GetRandomFileName()).tmp"
            try {
                [System.IO.File]::WriteAllText($tmpPath, $jsonOut, (New-Object System.Text.UTF8Encoding($false)))
                Move-Item -LiteralPath $tmpPath -Destination $ConfigPath -Force
            } finally {
                if (Test-Path -LiteralPath $tmpPath) {
                    try { Remove-Item -LiteralPath $tmpPath -Force } catch { }
                }
            }
            if ($backedUp) {
                Write-Host "[OK] 已备份至 $bak 并更新 $ConfigPath" -ForegroundColor Green
            } else {
                Write-Host "[OK] 已新建并写入 $ConfigPath" -ForegroundColor Green
            }
        }
    }
}
finally {
    $client.Dispose()
}
