# Protokół mobilny Homelab Control Center

## 1. Architektura

Aplikacja Windows może uruchomić lokalny serwer Kestrel na konfigurowalnym porcie (domyślnie `8443`) i udostępniać:

- HTTPS REST pod `https://<host>:8443/api/v1`,
- WebSocket pod `wss://<host>:8443/api/v1/ws`,
- certyfikat TLS typu self-signed zapisany w magazynie certyfikatów bieżącego użytkownika Windows.

Serwer jest włączany wyłącznie w ustawieniach aplikacji lub przyciskiem **Uruchom**. Nasłuchuje na interfejsach LAN, ale nie jest publikowany w internecie. Klient mobilny nie powinien bezwarunkowo akceptować certyfikatu self-signed. Musi porównać fingerprint SHA-256 certyfikatu serwera z polem `fingerprint` z kodu QR.

Port w lokalnej zaporze Windows może wymagać reguły przychodzącej ograniczonej do profilu `Private`, zdalnego podsieci LAN/VPN albo konkretnych hostów. Zalecany model wdrożenia to LAN domowy albo zaufany VPN. Nie należy wystawiać portu `8443` przekierowaniem NAT/port forwarding na internet.

## 2. Payload kodu QR

Kod QR zawiera jeden dokument JSON zakodowany w UTF-8:

```json
{
  "v": 1,
  "app": "HomelabControlCenter",
  "host": "192.168.1.25",
  "port": 8443,
  "tls": true,
  "token": "9f6a...tymczasowy_token...",
  "fingerprint": "A1B2C3...SHA256_DER..."
}
```

| Pole | Typ | Wymagane | Znaczenie |
| --- | --- | --- | --- |
| `v` | integer | tak | Wersja formatu QR. Aktualna wartość: `1`. Klient musi odrzucić nieznaną wersję. |
| `app` | string | tak | Stały identyfikator aplikacji: `HomelabControlCenter`. |
| `host` | string | tak | IPv4/IPv6 lub nazwa hosta osiągalna z urządzenia mobilnego. |
| `port` | integer | tak | Port HTTPS, zakres `1024-65535`. |
| `tls` | boolean | tak | Dla tej wersji zawsze `true`. |
| `token` | string | tak | Losowy token parowania o wielkości 192 bitów, jednorazowy, ważny 5 minut. |
| `fingerprint` | string | tak | Wielkie litery szesnastkowe, SHA-256 certyfikatu DER, bez dwukropków. |

QR nie zawiera nazwy użytkownika, hasła, tokenu Orbit, hasła SSH ani długotrwałego tokenu API. Payload jest tajny do czasu użycia, ponieważ zawiera token parowania. Następny kod musi unieważniać poprzedni token parowania w pamięci komputera.

## 3. Parowanie i autoryzacja

1. Użytkownik uruchamia serwer mobilny w ustawieniach aplikacji Windows.
2. Aplikacja wybiera aktualny adres LAN, uruchamia HTTPS i generuje token ważny 5 minut.
3. Telefon skanuje QR, sprawdza `v`, `app`, `tls` i zapisuje fingerprint.
4. Telefon łączy się z `https://host:port`, odrzucając certyfikat, jeśli jego SHA-256 nie jest identyczny z fingerprintem z QR.
5. Telefon wysyła `POST /api/v1/pair` z tokenem i nazwą urządzenia.
6. Serwer kasuje token parowania przed odpowiedzią sukcesu, generuje losowy 256-bitowy token dostępu i zapisuje wyłącznie jego hash SHA-256.
7. Telefon zapisuje otrzymany token w bezpiecznym magazynie systemowym (Android Keystore/EncryptedSharedPreferences) i w kolejnych żądaniach wysyła:

   ```http
   Authorization: Bearer <token>
   ```

8. Token nie jest zwracany ponownie przez API. Serwer przechowuje identyfikator, nazwę urządzenia, hash tokenu oraz daty ostatnio widzianego i parowania.
9. Użytkownik może unieważnić urządzenie z listy **Sparowane urządzenia** w aplikacji. Po unieważnieniu wszystkie kolejne żądania z jego tokenem otrzymują `401 Unauthorized`.
10. Restart aplikacji zachowuje urządzenia, ale token parowania oraz otwarte połączenia WebSocket nie są zachowywane. Certyfikat jest ponownie używany z magazynu użytkownika.

## 4. REST API

Bazowy adres:

```text
https://192.168.1.25:8443/api/v1
```

Jeżeli endpoint nie jest opisany jako publiczny, wymaga nagłówka:

```http
Authorization: Bearer <access_token>
Accept: application/json
```

### `GET /health`

Publiczny test dostępności serwera.

Przykładowa odpowiedź `200`:

```json
{
  "status": "ok",
  "app": "HomelabControlCenter",
  "version": "1.1.0"
}
```

### `POST /pair`

Wymienia jednorazowy token z QR. Endpoint nie używa nagłówka `Authorization`.

Request:

```json
{
  "token": "token-z-kodu-qr",
  "deviceName": "Pixel użytkownika"
}
```

Response `200`:

```json
{
  "accessToken": "losowy_dlugotrwaly_token",
  "tokenType": "Bearer",
  "deviceId": "2aa0f...",
  "pairedAt": "2026-12-21T18:00:00+00:00"
}
```

### `GET /hosts`

Zwraca listę skonfigurowanych hostów oraz stan ostatniego testu ping.

Response `200`:

```json
{
  "hosts": [
    {
      "name": "Proxmox",
      "address": "192.168.1.10",
      "type": "Server",
      "online": true,
      "latencyMs": 3,
      "status": "Online"
    }
  ]
}
```

### `GET /services`

Zwraca usługi widoczne w bieżącej sesji Orbit.

Response `200`:

```json
{
  "services": [
    {
      "id": "container-id",
      "name": "Home Assistant",
      "type": "ghcr.io/home-assistant/home-assistant:stable",
      "status": "Up 2 days",
      "url": "http://192.168.1.20:8123"
    }
  ]
}
```

Pole `url` może mieć wartość `null`.

### `GET /events`

Zwraca maksymalnie 100 ostatnich zdarzeń, od najstarszego do najnowszego.

Response `200`:

```json
{
  "events": [
    {
      "timestamp": "2026-12-21T18:00:00+01:00",
      "level": "INFO",
      "message": "Odświeżono 4 hostów; online 3."
    }
  ]
}
```

### `GET /devices`

Zwraca listę urządzeń sparowanych z tym komputerem. Hash tokenu nigdy nie jest zwracany.

### `DELETE /devices/{id}`

Unieważnia token bieżącego urządzenia. Wersja `1` pozwala tokenowi usuwać wyłącznie urządzenie, do którego jest przypisany. Unieważnienie dowolnego urządzenia przez administratora odbywa się lokalnie w UI Windows.

Response `200`:

```json
{
  "revoked": true
}
```

### Kody błędów

Każdy jawny błąd API jest zwracany jako JSON z polem `error`.

| Kod | Znaczenie |
| --- | --- |
| `400 Bad Request` | Brak wymaganych pól, zły format JSON lub próba połączenia WebSocket bez upgrade. |
| `401 Unauthorized` | Brak nagłówka Bearer, token odwołany, niepoprawny albo wygasły token parowania. |
| `403 Forbidden` | Żądanie poprawnie autoryzowane, ale dotyczy zasobu innego urządzenia. |
| `404 Not Found` | Nieznany endpoint lub identyfikator zasobu. |
| `500 Internal Server Error` | Nieoczekiwany błąd aplikacji/serwera. Klient nie powinien ponawiać nieskończenie; szczegóły pozostają w lokalnym logu Windows. |

Przykład:

```json
{
  "error": "Wymagany poprawny token Bearer."
}
```

## 5. Zdarzenia real-time

Połączenie:

```text
wss://192.168.1.25:8443/api/v1/ws
Authorization: Bearer <token>
```

Serwer wysyła komunikaty tekstowe JSON:

```json
{
  "type": "event",
  "event": {
    "timestamp": "2026-12-21T18:00:00+01:00",
    "level": "ERROR",
    "message": "Ping NAS: host nie odpowiada."
  }
}
```

Obecnie obsługiwany `type` to `event`. Klient powinien ignorować nieznane typy dodane w przyszłości. Po utracie połączenia klient może ponowić `GET /events`, a następnie połączyć WebSocket. Nie wysyłać haseł, wyników SSH ani pełnych konfiguracji przez ten kanał.

## 6. Zasady bezpieczeństwa

- Wszystkie niezaufane żądania przechodzą przez TLS; `tls: false` nie jest poprawną konfiguracją QR wersji `1`.
- Klient przypina fingerprint SHA-256 certyfikatu i nigdy nie używa opcji „zaakceptuj dowolny certyfikat”.
- QR i token parowania mają czas życia 5 minut; token jest unieważniany po pierwszym użyciu.
- Długotrwałe tokeny są przechowywane przez serwer tylko jako hash. QR nie przenosi haseł ani tokenów innych usług.
- Każda odpowiedź endpointu autoryzowanego jest prywatna; klient nie powinien logować nagłówków `Authorization`.
- Serwer jest przeznaczony tylko dla zaufanego LAN/VPN. Nie eksponować portu publicznie i ograniczać firewall do potrzebnych podsieci.
- Unieważnienie na PC natychmiast blokuje kolejne REST i WebSocket po ponownym połączeniu/żądaniu.
- Przed zwiększeniem wersji `v` klient i serwer muszą wspierać migrację pól. Nie należy zmieniać semantyki istniejących pól w wersji `1`.

## 7. Test ręczny

1. Włącz **Połącz aplikację mobilną → Uruchom**.
2. Kliknij **Nowy kod QR** i sprawdź adres LAN, port oraz fingerprint.
3. Zeskanuj QR klientem testowym albo skopiuj payload JSON.
4. Wyślij `POST /pair`, zapisując `accessToken`.
5. Sprawdź `GET /hosts`, `GET /services` i `GET /events` z nagłówkiem Bearer.
6. Otwórz `wss://host:port/api/v1/ws` z tym samym nagłówkiem, następnie ręcznie odśwież hosty.
7. Unieważnij urządzenie z UI i potwierdź odpowiedź `401` na kolejne żądanie.
