<#
.SYNOPSIS
  Eşzamanlılık, idempotency ve ödeme senaryolarını uçtan uca gösterir (PowerShell 7+).

.EXAMPLE
  ./scripts/demo.ps1                                  # docker compose (nginx): http://localhost:8080
  ./scripts/demo.ps1 -BaseUrl http://localhost:5080 -Users 50
#>
param(
    [string]$BaseUrl = "http://localhost:8080",
    [int]$Users = 20
)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw "Bu betik PowerShell 7+ gerektirir (ForEach-Object -Parallel)."
}

function Send-Post([string]$Url, $Body, [string]$Key) {
    $json = $Body | ConvertTo-Json -Depth 5
    Invoke-WebRequest -Method Post -Uri $Url -Body $json -ContentType "application/json" `
        -Headers @{ "Idempotency-Key" = $Key } -SkipHttpErrorCheck
}

function Get-Code($Response) {
    try { ($Response.Content | ConvertFrom-Json).code } catch { $null }
}

$ev = (Invoke-RestMethod "$BaseUrl/api/events")[0]
$eventId = $ev.id
Write-Host "Etkinlik: $($ev.name) ($eventId)" -ForegroundColor Cyan

# -----------------------------------------------------------------------------
# 1) Yarış: N kullanıcı AYNI ANDA aynı koltuğa
# -----------------------------------------------------------------------------
$seat = (Invoke-RestMethod "$BaseUrl/api/events/$eventId/seats?status=Available")[0]
$seatId = $seat.id
Write-Host "`n[1] $Users kullanıcı aynı anda $($seat.label) koltuğunu almaya çalışıyor..." -ForegroundColor Yellow

$results = 1..$Users | ForEach-Object -ThrottleLimit $Users -Parallel {
    $url = "$($using:BaseUrl)/api/bookings"
    $body = @{ eventId = $using:eventId; seatIds = @($using:seatId); customerEmail = "user$_@example.com" } | ConvertTo-Json
    $r = Invoke-WebRequest -Method Post -Uri $url -Body $body -ContentType "application/json" `
        -Headers @{ "Idempotency-Key" = [guid]::NewGuid().ToString() } -SkipHttpErrorCheck
    $code = if ([int]$r.StatusCode -eq 201) { "OK" } else { try { ($r.Content | ConvertFrom-Json).code } catch { "?" } }
    [pscustomobject]@{
        User     = $_
        Status   = [int]$r.StatusCode
        Code     = $code
        Instance = "$($r.Headers['X-Instance'])"
    }
}

$results | Group-Object Status, Code | Sort-Object Count -Descending |
    Select-Object Count, @{ n = "Sonuç"; e = { $_.Name } } | Format-Table -AutoSize
$results | Group-Object Instance | Select-Object Count, @{ n = "Replika"; e = { $_.Name } } | Format-Table -AutoSize

$winners = @($results | Where-Object Status -eq 201)
if ($winners.Count -eq 1) {
    Write-Host "OK: Koltuğu yalnızca 1 kişi aldı (user$($winners[0].User))." -ForegroundColor Green
}
else {
    Write-Host "BEKLENMEYEN: $($winners.Count) kazanan!" -ForegroundColor Red
}

# -----------------------------------------------------------------------------
# 2) Idempotency: aynı istek + aynı anahtar → aynı sonuç, tek rezervasyon
# -----------------------------------------------------------------------------
$seat2 = (Invoke-RestMethod "$BaseUrl/api/events/$eventId/seats?status=Available")[0]
$key = [guid]::NewGuid().ToString()
$body = @{ eventId = $eventId; seatIds = @($seat2.id); customerEmail = "idem@example.com" }
Write-Host "`n[2] Aynı istek aynı Idempotency-Key ile iki kez gönderiliyor (ağ kopması / retry simülasyonu)..." -ForegroundColor Yellow

$first = Send-Post "$BaseUrl/api/bookings" $body $key
$second = Send-Post "$BaseUrl/api/bookings" $body $key
$booking = $first.Content | ConvertFrom-Json
$replayed = $second.Content | ConvertFrom-Json
Write-Host ("  1. yanıt: {0}  bookingId={1}" -f [int]$first.StatusCode, $booking.id)
Write-Host ("  2. yanıt: {0}  bookingId={1}  Idempotent-Replayed={2}" -f [int]$second.StatusCode, $replayed.id, "$($second.Headers['Idempotent-Replayed'])")

$other = Send-Post "$BaseUrl/api/bookings" @{ eventId = $eventId; seatIds = @($seat2.id); customerEmail = "baska@example.com" } $key
Write-Host ("  Aynı anahtar + FARKLI gövde: {0} {1}" -f [int]$other.StatusCode, (Get-Code $other))

# -----------------------------------------------------------------------------
# 3) Ödeme: sağlayıcı zaman aşımı → aynı anahtarla tekrar → tek çekim
# -----------------------------------------------------------------------------
Write-Host "`n[3] Ödeme: ilk yanıt kayboluyor (tok_timeout_once), istemci aynı anahtarla tekrar deniyor..." -ForegroundColor Yellow
$payKey = [guid]::NewGuid().ToString()
$payBody = @{ cardToken = "tok_timeout_once" }
$p1 = Send-Post "$BaseUrl/api/bookings/$($booking.id)/payment" $payBody $payKey
Write-Host ("  1. deneme: {0} {1}" -f [int]$p1.StatusCode, (Get-Code $p1))
$p2 = Send-Post "$BaseUrl/api/bookings/$($booking.id)/payment" $payBody $payKey
$paid = $p2.Content | ConvertFrom-Json
Write-Host ("  2. deneme: {0} status={1} bilet(ler)={2}" -f [int]$p2.StatusCode, $paid.status, ($paid.tickets.code -join ", "))
$charges = @($paid.payments | Where-Object status -eq "Succeeded")
Write-Host ("  Başarılı ödeme kaydı: {0} (charge: {1})" -f $charges.Count, ($charges.providerChargeId -join ", "))

# -----------------------------------------------------------------------------
# 4) Bildirimler (Transactional Outbox → e-posta)
# -----------------------------------------------------------------------------
Start-Sleep -Seconds 3
Write-Host "`n[4] idem@example.com adresine giden bildirimler:" -ForegroundColor Yellow
Invoke-RestMethod "$BaseUrl/api/notifications?email=idem@example.com" |
    Select-Object type, subject | Format-Table -AutoSize
