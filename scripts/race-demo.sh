#!/usr/bin/env bash
# Aynı koltuğa N eşzamanlı rezervasyon isteği gönderir. Beklenen: 1 x 201, geri kalanı 409.
# Gereksinimler: curl, jq
# Kullanım: ./scripts/race-demo.sh            (varsayılan: http://localhost:8080, 20 istek)
#           BASE_URL=http://localhost:5080 USERS=50 ./scripts/race-demo.sh
set -euo pipefail

BASE_URL="${BASE_URL:-http://localhost:8080}"
USERS="${USERS:-20}"

EVENT_ID=$(curl -fsS "$BASE_URL/api/events" | jq -r '.[0].id')
SEAT_JSON=$(curl -fsS "$BASE_URL/api/events/$EVENT_ID/seats?status=Available" | jq -c '.[0]')
SEAT_ID=$(echo "$SEAT_JSON" | jq -r '.id')
SEAT_LABEL=$(echo "$SEAT_JSON" | jq -r '.label')

echo "Etkinlik: $EVENT_ID"
echo "$USERS istek aynı anda $SEAT_LABEL koltuğu için gönderiliyor..."

export BASE_URL EVENT_ID SEAT_ID
seq 1 "$USERS" | xargs -P "$USERS" -I{} bash -c '
  key=$(cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen)
  curl -s -o /dev/null -w "%{http_code}\n" -X POST "$BASE_URL/api/bookings" \
    -H "Content-Type: application/json" \
    -H "Idempotency-Key: $key" \
    -d "{\"eventId\":\"$EVENT_ID\",\"seatIds\":[\"$SEAT_ID\"],\"customerEmail\":\"user{}@example.com\"}"
' | sort | uniq -c

echo "Beklenen: 1 x 201 (Created), geri kalanı 409 (SEAT_LOCKED / SEAT_UNAVAILABLE)."
