<#
.SYNOPSIS
Bezsekretna weryfikacja dymna i bezpieczeństwa działającego wdrożenia produkcyjnego SportRental (RentSpot).

.DESCRIPTION
Sprawdza live:
1. /health (HTTP 200, status=healthy, qaMode=false, checks.database=healthy),
2. /health/ready (HTTP 200; ostrzega, jeśli status to Degraded),
3. /api/legal/info (kompletność publicznych danych Operatora w trybie -RequireCommercialReady),
4. /home (nagłówki bezpieczeństwa: HSTS, CSP z frame-ancestors 'none' i object-src 'none', X-Content-Type-Options, X-Frame-Options, Referrer-Policy, Permissions-Policy),
5. /robots.txt oraz /sitemap.xml (zgodność z bazową domeną),
6. Zamknięcie powierzchni deweloperskich i prywatnych (/swagger/index.html, /files/_private/probe.pdf, /kombajn/qa/errors -> 404),
7. Opcjonalne przekierowanie kanoniczne 301 z dodatkowych hostów (-RedirectFromHosts).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BaseUrl,
    [string[]]$RedirectFromHosts = @(),
    [switch]$RequireCommercialReady,
    [int]$TimeoutSeconds = 15
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$base = $BaseUrl.Trim().TrimEnd("/")
if (-not ($base.StartsWith("https://", [StringComparison]::OrdinalIgnoreCase))) {
    throw "Parametr -BaseUrl musi być adresem HTTPS (otrzymano: '$BaseUrl')."
}

$failures = [System.Collections.Generic.List[string]]::new()
$warnings = [System.Collections.Generic.List[string]]::new()

function Pass([string]$msg) { Write-Host "[PASS] $msg" -ForegroundColor Green }
function Warn([string]$msg) { Write-Host "[WARN] $msg" -ForegroundColor Yellow; $warnings.Add($msg) | Out-Null }
function Fail([string]$msg) { Write-Host "[FAIL] $msg" -ForegroundColor Red; $failures.Add($msg) | Out-Null }

function Get-HttpStatusNoRedirect([string]$url) {
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds($TimeoutSeconds)
    try {
        $resp = $client.GetAsync($url).GetAwaiter().GetResult()
        $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        return [pscustomobject]@{
            StatusCode = [int]$resp.StatusCode
            Headers    = $resp.Headers
            Content    = $body
        }
    }
    finally {
        $client.Dispose()
        $handler.Dispose()
    }
}

Write-Host "==> Weryfikacja produkcyjna: $base" -ForegroundColor Cyan

# 1. /health
try {
    $h = Get-HttpStatusNoRedirect "$base/health"
    if ($h.StatusCode -ne 200) {
        Fail "/health zwrócił HTTP $($h.StatusCode)"
    } else {
        $json = $h.Content | ConvertFrom-Json
        if ($json.status -ne "healthy") { Fail "/health status=$($json.status)" }
        elseif ($json.qaMode -ne $false) { Fail "/health qaMode=$($json.qaMode) (w produkcji musi być false)" }
        elseif ($json.checks.database.status -ne "healthy") { Fail "/health checks.database.status=$($json.checks.database.status)" }
        else { Pass "/health -> 200 healthy, qaMode=false, db=healthy (version=$($json.version))" }
    }
} catch {
    Fail "/health wyjątek: $($_.Exception.Message)"
}

# 2. /health/ready
try {
    $r = Get-HttpStatusNoRedirect "$base/health/ready"
    $readyText = $r.Content.Trim()
    if ($r.StatusCode -ne 200) {
        Fail "/health/ready zwrócił HTTP $($r.StatusCode) ($readyText)"
    } elseif ($readyText -eq "Degraded") {
        if ($RequireCommercialReady) {
            Fail "/health/ready zwrócił Degraded — brak kompletnej konfiguracji komercyjnej (sprawdź log startowy 'Production readiness audit')."
        } else {
            Warn "/health/ready -> 200 Degraded (aplikacja działa, ale brak części konfiguracji go-live; sprawdź logi startowe)."
        }
    } else {
        Pass "/health/ready -> 200 $readyText"
    }
} catch {
    Fail "/health/ready wyjątek: $($_.Exception.Message)"
}

# 3. /api/legal/info
try {
    $l = Get-HttpStatusNoRedirect "$base/api/legal/info"
    if ($l.StatusCode -ne 200) {
        Fail "/api/legal/info zwrócił HTTP $($l.StatusCode)"
    } else {
        $legal = $l.Content | ConvertFrom-Json
        if ($legal.isOperatorDataComplete -eq $true) {
            Pass "/api/legal/info -> dane Operatora kompletne (wersja regulaminu: $($legal.termsVersion))"
        } elseif ($RequireCommercialReady) {
            Fail "/api/legal/info -> isOperatorDataComplete=false (/terms i /privacy pokazują baner wersji roboczej)"
        } else {
            Warn "/api/legal/info -> isOperatorDataComplete=false (uzupełnij Legal__Operator* przed ruchem komercyjnym)"
        }
    }
} catch {
    Fail "/api/legal/info wyjątek: $($_.Exception.Message)"
}

# 4. /home + nagłówki bezpieczeństwa
try {
    $homeResp = Get-HttpStatusNoRedirect "$base/home"
    if ($homeResp.StatusCode -ne 200) {
        Fail "/home zwrócił HTTP $($homeResp.StatusCode)"
    } else {
        $getHdr = {
            param([string]$name)
            $vals = $null
            if ($homeResp.Headers.TryGetValues($name, [ref]$vals)) { return ($vals -join ", ") }
            return ""
        }

        $hsts = & $getHdr "Strict-Transport-Security"
        $csp  = & $getHdr "Content-Security-Policy"
        $xcto = & $getHdr "X-Content-Type-Options"
        $xfo  = & $getHdr "X-Frame-Options"
        $ref  = & $getHdr "Referrer-Policy"
        $perm = & $getHdr "Permissions-Policy"

        $homeFailed = $false
        if ([string]::IsNullOrWhiteSpace($hsts)) { Fail "Brak nagłówka Strict-Transport-Security na /home"; $homeFailed = $true }
        if ($xcto -ne "nosniff") { Fail "X-Content-Type-Options='$xcto' (oczekiwane nosniff)"; $homeFailed = $true }
        if ($xfo -ne "DENY") { Fail "X-Frame-Options='$xfo' (oczekiwane DENY)"; $homeFailed = $true }
        if ([string]::IsNullOrWhiteSpace($ref)) { Fail "Brak nagłówka Referrer-Policy"; $homeFailed = $true }
        if ($perm -notmatch "camera=\(self\)" -or $perm -notmatch "microphone=\(self\)") { Fail "Nieoczekiwany Permissions-Policy='$perm'"; $homeFailed = $true }
        if ($csp -notmatch "default-src 'self'" -or $csp -notmatch "object-src 'none'" -or $csp -notmatch "frame-ancestors 'none'") {
            Fail "Content-Security-Policy niepełny lub nieobecny: '$csp'"
            $homeFailed = $true
        }

        if (-not $homeFailed) {
            Pass "/home -> 200 + komplet nagłówków bezpieczeństwa (HSTS, CSP, XFO, nosniff, Referrer, Permissions)"
        }
    }
} catch {
    Fail "/home wyjątek: $($_.Exception.Message)"
}

# 5. /robots.txt i /sitemap.xml
try {
    $robots = Get-HttpStatusNoRedirect "$base/robots.txt"
    $sitemap = Get-HttpStatusNoRedirect "$base/sitemap.xml"
    if ($robots.StatusCode -eq 200 -and $robots.Content -match [Regex]::Escape("Sitemap: $base/sitemap.xml")) {
        Pass "/robots.txt -> 200 z poprawnym Sitemap: $base/sitemap.xml"
    } else {
        Fail "/robots.txt (HTTP $($robots.StatusCode)) nie zawiera 'Sitemap: $base/sitemap.xml'"
    }
    if ($sitemap.StatusCode -eq 200 -and $sitemap.Content -match "<urlset") {
        Pass "/sitemap.xml -> 200 OK"
    } else {
        Fail "/sitemap.xml zwrócił HTTP $($sitemap.StatusCode)"
    }
} catch {
    Fail "SEO check wyjątek: $($_.Exception.Message)"
}

# 6. Zablokowane ścieżki developerskie / prywatne
foreach ($blockedPath in @("/swagger/index.html", "/files/_private/probe.pdf", "/kombajn/qa/errors")) {
    try {
        $b = Get-HttpStatusNoRedirect "$base$blockedPath"
        if ($b.StatusCode -eq 404) {
            Pass "$blockedPath -> 404 (poprawnie zablokowane)"
        } else {
            Fail "$blockedPath zwrócił HTTP $($b.StatusCode) zamiast 404"
        }
    } catch {
        Fail "$blockedPath wyjątek: $($_.Exception.Message)"
    }
}

# 7. Opcjonalne sprawdzenie 301 z domen pomocniczych
foreach ($altHost in $RedirectFromHosts) {
    $cleanHost = $altHost.Trim().TrimEnd("/") -replace "^https?://", ""
    if ([string]::IsNullOrWhiteSpace($cleanHost)) { continue }
    try {
        $redir = Get-HttpStatusNoRedirect "https://$cleanHost/home"
        $loc = if ($redir.Headers.Location) { $redir.Headers.Location.ToString() } else { "" }
        if ($redir.StatusCode -eq 301 -and $loc -eq "$base/home") {
            Pass "https://$cleanHost/home -> 301 $loc"
        } else {
            Fail "https://$cleanHost/home zwrócił HTTP $($redir.StatusCode) Location='$loc' (oczekiwane 301 -> $base/home)"
        }
    } catch {
        Fail "Sprawdzenie przekierowania z $cleanHost wyjątek: $($_.Exception.Message)"
    }
}

Write-Host ""
if ($failures.Count -gt 0) {
    Write-Host "WYNIK: NIEZALICZONE ($($failures.Count) błędów, $($warnings.Count) ostrzeżeń)." -ForegroundColor Red
    exit 1
}

if ($warnings.Count -gt 0) {
    Write-Host "WYNIK: ZALICZONE Z OSTRZEŻENIAMI ($($warnings.Count) ostrzeżeń — aplikacja żyje, domknij konfigurację go-live)." -ForegroundColor Yellow
} else {
    Write-Host "WYNIK: PEŁNY PASS — gotowe na ruch komercyjny." -ForegroundColor Green
}
exit 0
