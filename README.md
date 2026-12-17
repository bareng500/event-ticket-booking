# Etkinlik / Bilet Rezervasyon Sistemi

**Aynı koltuğa aynı anda iki kişi tıklarsa ne olur?** Bu depo, bu sorunun doğru cevabını veren; **eşzamanlılık kontrolü**, **dağıtık kilit** ve **idempotency** üzerine kurulu bir bilet rezervasyon uygulamasıdır.

`.NET 10` · `ASP.NET Core Minimal API` · `EF Core + PostgreSQL` · `Redis` · `Transactional Outbox` · `Docker Compose (2 API replikası + nginx)`

---

## Modüller

| Modül | Sorumluluk |
|---|---|
| **Event** | Etkinlik oluşturma/listeleme; salon düzeninden (bölüm × sıra × koltuk) koltuk envanteri üretme |
| **Seat Inventory** | Koltuk durumu `Available → Held → Sold`, koltuk kilitleri, koltuk haritası |
| **Booking** | Rezervasyon yaşam döngüsü `Pending → Confirmed / Cancelled / Expired`, süre aşımı |
| **Payment** | Idempotent tahsilat, otomatik iade (compensation), mutabakat (reconciliation) |
| **Notification** | Transactional Outbox + en-az-bir-kez teslim + idempotent tüketici ile e-posta bildirimleri |

Modüler monolit: modüller [`src/TicketBooking.Api/Modules`](src/TicketBooking.Api/Modules) altında, ortak altyapı (kilit, idempotency, outbox) [`Infrastructure`](src/TicketBooking.Api/Infrastructure) altındadır.

## Mimari

```mermaid
flowchart LR
    C[İstemci] --> N[nginx :8080]
    N --> A1[API replika 1]
    N --> A2[API replika 2]
    A1 --> R[(Redis<br/>dağıtık kilit)]
    A2 --> R
    A1 --> P[(PostgreSQL<br/>tek doğruluk kaynağı)]
    A2 --> P
    A1 -. "charge / refund<br/>(idempotency key)" .-> G[Ödeme sağlayıcı]
    A2 -.-> G
```

Her replikada aynı arka plan işleri çalışır; hepsi birden çok kopyanın aynı anda çalışmasına karşı güvenlidir:

| İş | Aralık | Ne yapar | Eşzamanlılık koruması |
|---|---|---|---|
| `HoldExpirationWorker` | 5 sn | Süresi dolan `Pending` rezervasyonları `Expired` yapar, koltukları bırakır | Rezervasyon kilidi + koşullu UPDATE |
| `PaymentReconciliationWorker` | 30 sn | Sonucu belirsiz kalan ödemeleri sağlayıcıdan sorgulayıp sonuçlandırır | Rezervasyon kilidi |
| `OutboxProcessor` | 2 sn | Outbox olaylarından bildirim gönderir | `FOR UPDATE SKIP LOCKED` |
| `IdempotencyCleanupWorker` | 10 dk | Süresi dolan idempotency kayıtlarını siler | İdempotent `DELETE` |

---

## 1) Aynı koltuğa iki kişi: katmanlı savunma

```
İstek A ─┐                    ┌─ Redis kilidi A'da ─► DB: UPDATE ... WHERE "Version" = @v ─► 201 Created
         ├─► aynı koltuk ─────┤
İstek B ─┘                    └─ kilit dolu → 250 ms bekle → koltuk artık Held ──────────► 409 SEAT_UNAVAILABLE
```

| # | Mekanizma | Ne sağlar | Kod |
|---|---|---|---|
| 1 | **Redis dağıtık kilit** — seçilen tüm koltukların anahtarları tek Lua betiğiyle atomik alınır | Aynı koltuk üzerinde tüm replikalar arasında tek işlem; yarışan istek hızla `409 SEAT_LOCKED` alır | [`SeatInventoryService.LockSeatsAsync`](src/TicketBooking.Api/Modules/Inventory/SeatInventoryService.cs) |
| 2 | **Optimistic concurrency** — `Seat.Version` concurrency token: `UPDATE ... WHERE "Version" = @eski` | Kilit etkisiz kalsa bile (TTL doldu, Redis failover) kayıp güncelleme olmaz → `409 SEAT_CONFLICT` | [`SeatInventoryService.HoldAsync`](src/TicketBooking.Api/Modules/Inventory/SeatInventoryService.cs) |
| 3 | **Koşullu UPDATE (compare-and-set)** — `Held → Sold` yalnızca `WHERE "BookingId" = @b AND "Status" = 'Held'` | Süresi dolmuş bir tutmayla satış yapılamaz; etkilenen satır sayısı kontrol edilir | [`SeatInventoryService.MarkSoldAsync`](src/TicketBooking.Api/Modules/Inventory/SeatInventoryService.cs) |
| 4 | **UNIQUE kısıtlar** — `Tickets(SeatId)`, `Payments(BookingId) WHERE Status IN ('Pending','Succeeded')` | Son savunma hattı: aynı koltuğa ikinci bilet, aynı rezervasyona ikinci aktif ödeme fiziksel olarak yazılamaz | [`Booking.cs`](src/TicketBooking.Api/Modules/Bookings/Booking.cs), [`Payment.cs`](src/TicketBooking.Api/Modules/Payments/Payment.cs) |

### Neden sadece kilit yetmez?

Redis kilidi TTL'lidir. Kilidi alan süreç uzun bir GC duraklaması yaşarsa, ağ gecikirse ya da Redis failover olursa kilit, sahibi hâlâ çalışırken düşebilir ve ikinci bir süreç aynı kilidi alabilir (Martin Kleppmann'ın Redlock eleştirisi). Bu yüzden bu projede:

- **Kilit = verimlilik.** Çakışmaları erken ve ucuza yakalar, veritabanını gereksiz yarıştan korur, kullanıcıya hızlı `409` döner.
- **Veritabanı = doğruluk.** Her durum geçişi, beklenen eski durumu `WHERE` koşulunda içeren koşullu bir yazmadır. Bu, fencing token'ın yaptığı işi görür: "geç kalmış" bir yazar yeni durumu sessizce ezemez.

Kilit, transaction **commit edildikten sonra** bırakılır (`await using` sırası); bir sonraki istek kilidi aldığında güncel durumu görür.

---

## 2) Dağıtık kilit (Redis)

[`IDistributedLock`](src/TicketBooking.Api/Infrastructure/Locking/IDistributedLock.cs) · [`RedisDistributedLock`](src/TicketBooking.Api/Infrastructure/Locking/RedisDistributedLock.cs)

- **Atomik çoklu kilit (hepsi ya da hiçbiri).** Kullanıcı 4 koltuk seçtiğinde 4 anahtar tek bir Lua betiğiyle kontrol edilip yazılır. Kısmi kilit tutulmadığı için "A 1'i tutup 2'yi bekler, B 2'yi tutup 1'i bekler" türü deadlock oluşmaz.

  ```lua
  for i = 1, #KEYS do
      if redis.call('EXISTS', KEYS[i]) == 1 then return 0 end
  end
  for i = 1, #KEYS do
      redis.call('SET', KEYS[i], ARGV[1], 'PX', ARGV[2])   -- ARGV[1] = token, ARGV[2] = TTL (ms)
  end
  return 1
  ```

- **Token ile güvenli bırakma.** Her kilit rastgele bir token taşır; bırakırken yalnızca değeri hâlâ bizim token'ımız olan anahtarlar silinir. TTL'i dolup başkası tarafından alınmış kilit yanlışlıkla silinmez.
- **TTL.** Süreç çökse bile kilit kendiliğinden düşer; uzun işler için `ExtendAsync` ile uzatılabilir.
- **Jitter'lı üstel geri çekilme.** Bekleyen istekler Redis'i aynı anda dövmez.
- **Redis Cluster uyumu.** Koltuk anahtarları `ticketing:lock:{event:<id>}:seat:<id>` biçimindedir; `{...}` hash tag'i sayesinde bir etkinliğin tüm koltuk kilitleri aynı slot'a düşer ve çok anahtarlı betik çalışabilir.

| Kilit | Anahtar | Kullanan | Bekleme |
|---|---|---|---|
| Koltuk | `ticketing:lock:{event:E}:seat:S` | Rezervasyon oluşturma | 250 ms, sonra `409 SEAT_LOCKED` |
| Rezervasyon | `ticketing:lock:booking:B` | Ödeme, iptal, süre aşımı, mutabakat | Ödeme/iptal 3 sn (`409 BOOKING_BUSY`); arka plan işleri beklemez, atlar |
| DB başlatma | `ticketing:lock:db-init` | Uygulama açılışı (şema + demo verisi) | 30 sn |

Rezervasyon kilidi sayesinde, ödeme sağlayıcısından yanıt beklenirken süre aşımı işi aynı rezervasyonu `Expired` yapıp koltukları bırakamaz.

---

## 3) Idempotency

Ağ koptuğunda istemci isteğin işlenip işlenmediğini bilemez ve tekrar dener. Bu tekrarın **çift rezervasyon** ya da **çift çekim** üretmemesi için idempotency dört katmanda uygulanır.

### 3.1 HTTP: `Idempotency-Key` başlığı

`POST /api/bookings` ve `POST /api/bookings/{id}/payment` için **zorunlu**, `POST /api/events` için isteğe bağlıdır. [`IdempotencyMiddleware`](src/TicketBooking.Api/Infrastructure/Idempotency/IdempotencyMiddleware.cs):

1. Parmak izi = SHA-256(method + path + gövde).
2. `INSERT ... ON CONFLICT ("Key") DO NOTHING` ile kayıt **atomik** olarak `InProgress` yazılır; aynı anahtarla yarışan isteklerden yalnızca biri kazanır.
3. İşleyici çalışır; yanıt (durum kodu, gövde, `Location`) yakalanıp saklanır.

| Durum | Yanıt |
|---|---|
| Aynı anahtar + aynı gövde, önceki istek tamamlanmış | Saklı yanıt **aynen** döner + `Idempotent-Replayed: true` (işlem tekrar çalışmaz) |
| Aynı anahtar, önceki istek hâlâ işleniyor | `409 IDEMPOTENCY_REQUEST_IN_PROGRESS` + `Retry-After` |
| Aynı anahtar + **farklı** gövde | `422 IDEMPOTENCY_KEY_REUSED` |
| İşleyici 5xx döndü / istisna fırladı | Kayıt silinir; aynı anahtarla güvenle tekrar denenebilir |
| İşleyen süreç çöktü (kayıt `InProgress` kaldı) | 30 sn'lik kira (`LockedUntil`) dolunca sıradaki istek kaydı compare-and-set ile devralır |

4xx yanıtlar da saklanır (Stripe davranışı): aynı anahtarla gelen tekrar, ilk sonucu görür; farklı bir deneme için yeni anahtar kullanılmalıdır. Middleware, `ExceptionHandler`'ın **dışında** konumlanır; böylece domain istisnalarından üretilen 4xx ProblemDetails yanıtları da saklanır ([`Program.cs`](src/TicketBooking.Api/Program.cs)).

### 3.2 Ödeme sağlayıcısı

- Sağlayıcıya gidecek anahtar (`charge-<paymentId>`) **sağlayıcı çağrılmadan önce** `Payments` tablosuna yazılır.
- Sağlayıcı zaman aşımına uğrarsa API `503` döner ve `Idempotency-Key` serbest bırakılır. İstemci tekrar denediğinde **aynı ödeme kaydı ve aynı sağlayıcı anahtarı** kullanılır; sağlayıcı yeni çekim yapmaz, ilk sonucu döner.
- İade anahtarı da deterministiktir (`refund-<paymentId>`): iade tekrar denense bile tek iade yapılır.

### 3.3 Doğal (domain) idempotency

- Onaylanmış rezervasyona tekrar ödeme isteği → yeni çekim yok, mevcut sonuç döner.
- İptal edilmiş rezervasyonu tekrar iptal → `200`, durum değişmez.
- Durum geçişleri koşullu UPDATE'tir: aynı geçişi iki replika aynı anda denerse yalnızca biri uygular.

### 3.4 Outbox tüketicisi

Bildirimler en-az-bir-kez teslim edilir. Tüketici önce "bu olay için bildirim gönderildi mi?" diye bakar; `Notifications.OutboxMessageId` UNIQUE'tir. Gerçek bir e-posta sağlayıcısında aynı kimlik tekilleştirme anahtarı olarak gönderilmelidir.

---

## 4) Ödeme akışı, telafi ve mutabakat

```mermaid
sequenceDiagram
    autonumber
    participant C as İstemci
    participant API as API (herhangi bir replika)
    participant R as Redis
    participant DB as PostgreSQL
    participant PSP as Ödeme sağlayıcı
    C->>API: POST /api/bookings (Idempotency-Key)
    API->>DB: idempotency kaydı (INSERT ... ON CONFLICT DO NOTHING)
    API->>R: koltuk kilitleri (Lua, hepsi ya da hiçbiri)
    API->>DB: BEGIN · koltuklar Available→Held (Version) · Booking + Outbox · COMMIT
    API->>R: kilitleri token ile bırak
    API-->>C: 201 Created (Pending, ExpiresAt)
    C->>API: POST /api/bookings/{id}/payment (Idempotency-Key)
    API->>R: rezervasyon kilidi
    API->>DB: Payment(Pending, charge-key) — sağlayıcıdan ÖNCE
    API->>PSP: Charge(charge-key)
    PSP-->>API: başarılı (aynı anahtar = aynı çekim)
    API->>DB: BEGIN · koltuklar Held→Sold (CAS) · Ticket (UNIQUE SeatId) · Confirmed · Outbox · COMMIT
    API-->>C: 200 OK (biletler)
    Note over API,DB: OutboxProcessor (FOR UPDATE SKIP LOCKED) → e-posta bildirimi
```

- **Telafi (compensation).** Para çekildi ama koltuklar artık bu rezervasyonda değilse (ör. tutma süresi doldu ve süre aşımı işlendi), onay transaction'ı geri alınır ve ödeme **otomatik iade** edilir → `409 HOLD_LOST`.
- **Mutabakat (reconciliation).** Sağlayıcı çekimi yaptı ama yanıt kayboldu ve istemci bir daha denemedi → ödeme `Pending` kalır. `PaymentReconciliationWorker` 1 dakikadan eski `Pending` ödemeleri sağlayıcıdan sorgular: çekim yoksa `Failed`; çekim var ve tutma hâlâ geçerliyse rezervasyonu **onaylar**; tutma geçmişse **iade eder**.
- Uzak çağrı sırasında DB transaction'ı açık tutulmaz.

## 5) Bildirimler: Transactional Outbox

- Olaylar (`booking.created`, `booking.confirmed`, `booking.cancelled`, `booking.expired`, `payment.refunded`) iş verisiyle **aynı transaction'da** `OutboxMessages` tablosuna yazılır. "Rezervasyon onaylandı ama bildirim kayboldu" ya da "bildirim gitti ama işlem geri alındı" durumu oluşmaz.
- [`OutboxProcessor`](src/TicketBooking.Api/Infrastructure/Outbox/OutboxProcessor.cs) `SELECT ... FOR UPDATE SKIP LOCKED` ile toplu mesaj alır; birden çok replika çalışsa da bir mesajı aynı anda yalnızca biri işler.
- Hata durumunda üstel geri çekilme (2, 4, 8 ... sn); 10 denemeden sonra mesaj 1 gün bekletilir.
- Demo gönderici e-postayı loglar; gönderilenler `GET /api/notifications` ile görülebilir.

---

## Çalıştırma

Bağlantı dizeleri ve parolalar **dosyada tutulmaz**; ortam değişkeni (yerelde user-secrets, bulutta App Settings / Key Vault) ile verilir.

### Docker Compose (önerilen)

```powershell
$env:POSTGRES_PASSWORD = "<güçlü-bir-parola>"   # bash: export POSTGRES_PASSWORD='<güçlü-bir-parola>'
docker compose up --build
```

İsterseniz ortam değişkeni yerine proje kökünde `POSTGRES_PASSWORD=<parola>` satırını içeren bir `.env` dosyası oluşturabilirsiniz (`.env` git'e girmez).

| Adres | Açıklama |
|---|---|
| http://localhost:8080 | nginx → 2 API replikası (round-robin) |
| http://localhost:8080/scalar/v1 | API dokümantasyonu (OpenAPI + Scalar) |
| http://localhost:8080/health | Sağlık kontrolü |

Her yanıttaki `X-Instance` başlığı isteği hangi replikanın işlediğini gösterir. Açılışta 150 koltuklu bir demo etkinlik otomatik oluşturulur. Replika sayısını artırmak için: `docker compose up --build --scale api=4` ve ardından `docker compose restart nginx`.

### Yerel geliştirme (`dotnet run`)

Gereksinim: .NET 10 SDK.

```powershell
$env:POSTGRES_PASSWORD = "<güçlü-bir-parola>"
docker compose up -d postgres redis

dotnet user-secrets --project src/TicketBooking.Api set "ConnectionStrings:Postgres" "Host=localhost;Port=5432;Database=ticketing;Username=ticketing;Password=<aynı-parola>"
dotnet user-secrets --project src/TicketBooking.Api set "ConnectionStrings:Redis" "localhost:6379"

dotnet run --project src/TicketBooking.Api       # http://localhost:5080/scalar/v1
```

user-secrets yerine `ConnectionStrings__Postgres` / `ConnectionStrings__Redis` ortam değişkenleri de kullanılabilir.

### Ayarlar

`appsettings.json` → `Ticketing` bölümü (ortam değişkeniyle ezilebilir, ör. `Ticketing__HoldDuration=00:01:00`):

| Ayar | Varsayılan | Açıklama |
|---|---|---|
| `HoldDuration` | `00:10:00` | Koltuk tutma süresi |
| `MaxSeatsPerBooking` | `10` | Bir rezervasyondaki en fazla koltuk |
| `SeatLockTtl` / `SeatLockWait` | `15 sn` / `250 ms` | Koltuk kilidi TTL'i ve bekleme süresi |
| `BookingLockTtl` / `BookingLockWait` | `30 sn` / `3 sn` | Rezervasyon kilidi |
| `PaymentReconciliationAge` | `00:01:00` | Bu süreden eski `Pending` ödemeler mutabakata girer |
| `IdempotencyRetention` | `1.00:00:00` | Idempotency kayıtlarının saklama süresi |
| `IdempotencyInProgressTimeout` | `00:00:30` | Çöken isteğin kaydının devralınabilmesi için süre |

---

## API

| Metot | Yol | Açıklama | `Idempotency-Key` |
|---|---|---|---|
| GET | `/api/events` | Etkinlikler + doluluk özeti | – |
| POST | `/api/events` | Etkinlik ve koltuk envanteri oluştur | isteğe bağlı |
| GET | `/api/events/{eventId}` | Etkinlik detayı | – |
| GET | `/api/events/{eventId}/seats?status=Available` | Koltuk haritası | – |
| POST | `/api/bookings` | Koltukları tut, `Pending` rezervasyon oluştur | **zorunlu** |
| GET | `/api/bookings/{bookingId}` | Rezervasyon (koltuklar, biletler, ödemeler) | – |
| GET | `/api/bookings?email=` | Müşterinin son 50 rezervasyonu (`email` zorunlu, yoksa `400 EMAIL_REQUIRED`) | – |
| POST | `/api/bookings/{bookingId}/payment` | Öde, biletleri kes | **zorunlu** |
| POST | `/api/bookings/{bookingId}/cancel` | Ödenmemiş rezervasyonu iptal et | – (doğal olarak idempotent) |
| GET | `/api/notifications?email=` | Gönderilen bildirimler | – |

Hatalar RFC 7807 ProblemDetails biçimindedir; `code` alanı makine tarafından okunur:

| HTTP | `code` | Anlamı |
|---|---|---|
| 400 | `INVALID_*`, `*_REQUIRED`, `DUPLICATE_SECTION`, `TOO_MANY_SEATS` | Girdi doğrulama hatası; `title` alanı hangi kuralın ihlal edildiğini söyler |
| 404 | `EVENT_NOT_FOUND`, `BOOKING_NOT_FOUND`, `SEAT_NOT_FOUND` | Kayıt bulunamadı |
| 409 | `SEAT_LOCKED` | Koltuk şu anda başka bir istek tarafından işleniyor (dağıtık kilit) |
| 409 | `SEAT_UNAVAILABLE` | Koltuk zaten tutulmuş / satılmış |
| 409 | `SEAT_CONFLICT` | Optimistic concurrency çakışması |
| 409 | `BOOKING_BUSY` | Rezervasyon üzerinde başka bir işlem sürüyor |
| 409 | `BOOKING_EXPIRED` | Tutma süresi doldu |
| 409 | `HOLD_LOST` | Ödeme alındı ama tutma kaybedildi → otomatik iade edildi |
| 402 | `PAYMENT_DECLINED` | Kart reddedildi |
| 503 | `PAYMENT_PROVIDER_UNAVAILABLE` | Sağlayıcı yanıt vermedi; aynı anahtarla tekrar deneyin |
| 400 | `IDEMPOTENCY_KEY_REQUIRED` | `Idempotency-Key` başlığı eksik |
| 400 | `IDEMPOTENCY_KEY_TOO_LONG` | `Idempotency-Key` 128 karakterden uzun |
| 409 | `IDEMPOTENCY_REQUEST_IN_PROGRESS` | Aynı anahtarlı istek hâlâ işleniyor |
| 413 | `PAYLOAD_TOO_LARGE` | Idempotency korumalı istekte gövde 256 KB'ı aşıyor (`Content-Length` olmayan chunked isteklerde de) |
| 422 | `IDEMPOTENCY_KEY_REUSED` | Anahtar farklı bir gövdeyle kullanılmış |

### Test kartları

| `cardToken` | Davranış |
|---|---|
| `tok_visa` | Başarılı çekim |
| `tok_declined` | Reddedilir → `402` |
| `tok_timeout_once` | Çekim yapılır ama ilk yanıt kaybolur → `503`; aynı anahtarla tekrar → `200`, **tek çekim** |

---

## Demo senaryoları

### PowerShell 7

```powershell
./scripts/demo.ps1               # varsayılan: http://localhost:8080, 20 eşzamanlı kullanıcı
./scripts/demo.ps1 -Users 100
```

1. **Yarış:** N kullanıcı aynı koltuğa aynı anda istek atar → tam olarak **1 × 201**, geri kalanı `409`. İsteklerin iki replikaya dağıldığı da görülür.
2. **Idempotency:** aynı istek aynı anahtarla iki kez → aynı `bookingId`, ikincide `Idempotent-Replayed: true`; aynı anahtar + farklı gövde → `422`.
3. **Ödeme zaman aşımı:** `tok_timeout_once` ile ilk deneme `503`, aynı anahtarla ikinci deneme `200`; loglarda tek `ÇEKİM` satırı.
4. **Bildirimler:** outbox üzerinden gönderilen e-postalar.

### Bash

```bash
./scripts/race-demo.sh                 # gereksinim: curl, jq
USERS=50 ./scripts/race-demo.sh
```

### HTTP dosyası

[`TicketBooking.Api.http`](src/TicketBooking.Api/TicketBooking.Api.http) — Visual Studio, VS Code (REST Client) veya Rider ile adım adım.

---

## Proje yapısı

```
├── docker-compose.yml              PostgreSQL, Redis, 2 × API, nginx
├── Dockerfile
├── deploy/nginx.conf               Replikalar arası round-robin
├── scripts/                        demo.ps1, race-demo.sh
└── src/TicketBooking.Api
    ├── Program.cs                  DI, middleware sırası, endpoint'ler
    ├── Common/                     Hata tipleri, ProblemDetails, PeriodicWorker, ayarlar
    ├── Infrastructure/
    │   ├── Locking/                IDistributedLock, RedisDistributedLock (Lua)
    │   ├── Idempotency/            Middleware, PostgreSQL deposu, temizlik işi
    │   ├── Outbox/                 OutboxMessage, OutboxProcessor (SKIP LOCKED)
    │   └── Persistence/            AppDbContext, kilitli şema oluşturma + demo verisi
    └── Modules/
        ├── Events/                 Event, EventService, uç noktalar
        ├── Inventory/              Seat, SeatInventoryService (kilit, Version, CAS)
        ├── Bookings/               Booking, BookingItem, Ticket, BookingService, süre aşımı işi
        ├── Payments/               Payment, FakePaymentGateway, PaymentService, mutabakat işi
        └── Notifications/          Notification, outbox tüketicisi, şablonlar, gönderici
```

## Üretim notları ve sınırlamalar

- Şema demo amaçlı `EnsureCreated` ile oluşturulur; gerçek projede EF Core migration'ları kullanılmalıdır.
- Kimlik doğrulama yoktur. Üretimde idempotency anahtarları kullanıcı/istemci kimliğiyle kapsamlanmalıdır (`{userId}:{key}`); aksi halde farklı istemciler aynı anahtarı kullanırsa birbirinin yanıtını görebilir.
- Tek Redis düğümü varsayılır. Kilit doğruluk için değil verimlilik için kullanıldığından bu kabul edilebilir; yine de üretimde Redis Sentinel/Cluster ve izleme önerilir.
- Parmak izi gövdenin baytları üzerinden hesaplanır; aynı JSON'un farklı alan sıralaması "farklı istek" sayılır.
- Ödeme sağlayıcısı sahtedir ([`FakePaymentGateway`](src/TicketBooking.Api/Modules/Payments/PaymentGateway.cs)). Gerçek entegrasyonda webhook imza doğrulaması ve webhook olay kimliğiyle tekilleştirme (inbox) eklenmelidir.
- Onaylanmış rezervasyonun iptali/iadesi kapsam dışıdır.
- Otomatik testler henüz yok. Yol haritası: Testcontainers (PostgreSQL + Redis) ile eşzamanlılık ve entegrasyon testleri.

## Lisans

MIT lisansı ile dağıtılır; ayrıntılar için [LICENSE](LICENSE) dosyasına bakın.
