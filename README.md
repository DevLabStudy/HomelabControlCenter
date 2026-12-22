# Homelab Control Center — with Orbit

**Homelab Control Center** to aplikacja desktopowa Windows dla homelabu, diagnostyki sieci i zarządzania serwerami SSH. Integracja **with Orbit** dodaje lekki panel Docker sterowany przez Orbit API — bez opuszczania aplikacji.

## Najważniejsze funkcje

- zarządzanie zapisanymi węzłami SSH i terminalem,
- narzędzia sieciowe: wykrywanie LAN, ping, traceroute, skan TCP i DNS,
- raport diagnostyczny komputera Windows,
- panel Docker **Powered by Orbit**:
  - logowanie do Orbit API,
  - lista kontenerów, obrazów, statusów i portów,
  - odświeżanie danych,
  - uruchamianie, zatrzymywanie i restart kontenerów,
  - otwieranie wystawionej usługi w nowej karcie przeglądarki,
  - przycisk przejścia do pełnego panelu web Orbit,
- ustawienia połączenia Orbit i parowanie mobilne QR,
- trwała lista hostów bez haseł, auto-odświeżanie, ping i filtry statusu,
- powiadomienia toast, log zdarzeń i zasobnik systemowy,
- autostart z Windows, import/eksport JSON bez sekretów,
- lokalny HTTPS API i bezpieczne parowanie przez prawdziwy kod QR,
- sprawdzanie GitHub Releases i auto-update z weryfikacją rozmiaru oraz SHA-256,
- gotowy skrypt instalatora Inno Setup.

## Wymagania

- Windows 10/11 64-bit,
- uruchomiony Orbit Control, lokalnie lub na serwerze,
- konto użytkownika w Orbit,
- Rider lub .NET SDK 10 tylko do kompilowania ze źródeł.

## Aktualizacja projektu w Riderze

1. Otwórz `HomelabControlCenter.sln` w Riderze.
2. Wybierz **Git → Pull** i pobierz najnowszy commit z `master`.
3. W Riderze wybierz **Build → Rebuild Solution**.
4. Uruchom aplikację przyciskiem ▶.

Jeśli Rider zgłosi konflikt lokalnych zmian, najpierw wykonaj commit albo użyj **Git → Stash**.

## Konfiguracja Orbit

W aplikacji otwórz **Ustawienia i Parowanie QR** i wpisz adres Orbit API:

```text
Adres API: http://localhost:5001
```

Domyślny adres działa, gdy Orbit jest uruchomiony na tym samym komputerze. Dla serwera w LAN wpisz jego osiągalny adres. Ustawienia adresu i wybranego certyfikatu są zapisywane lokalnie w `%LOCALAPPDATA%\HomelabControlCenter\orbit-settings.json`; hasło i token API nie są tam zapisywane. Dane logowania wpisz przy połączeniu. Następnie przejdź do **Docker i Kontenery** i kliknij **Połącz i odśwież**.

Przycisk **Panel web ↗** otwiera pełny Orbit Control w domyślnej przeglądarce. Przycisk **Otwórz usługę ↗** działa dla kontenerów z wystawionym portem HTTP.

## HTTPS i lokalne certyfikaty

Klient używa standardowej walidacji TLS .NET. Nie wyłącza sprawdzania certyfikatu. Dla HTTPS z prywatnym CA możesz wskazać publiczny certyfikat CA (`.cer`, `.crt` lub `.pem`) w ustawieniach aplikacji. Aplikacja ufa wtedy temu CA dla połączenia Orbit, ale nadal sprawdza łańcuch, ważność certyfikatu, przeznaczenie serwera TLS i zgodność nazwy hosta z certyfikatem. Bez wskazania pliku obowiązuje zaufanie systemu Windows.

Na Windows PowerShell wygeneruj prywatny CA i certyfikat serwera:

```powershell
.\scripts\New-LocalTlsCertificate.ps1 `
  -DnsName "orbit.home.arpa" `
  -OutputDirectory ".\certificates"
```

W razie potrzeby zmień nazwę DNS lub dodaj parametr `-IPAddress` z adresem używanym w swojej sieci. Nazwa wpisana w adresie API musi znajdować się w SAN certyfikatu, np. użyj `https://orbit.home.arpa:PORT`, jeżeli wygenerowano certyfikat z `-DnsName "orbit.home.arpa"`. Skrypt tworzy publiczny `homelab-local-ca.cer` i `homelab-server.pfx`; PFX zawiera klucz serwera i jest chroniony hasłem podanym przy uruchomieniu. Skonfiguruj Orbit, aby używał tego PFX. Prywatny klucz CA pozostaje nieeksportowalny w magazynie bieżącego użytkownika — nie udostępniaj go ani pliku PFX.

W aplikacji wpisz adres `https://...`, wybierz `homelab-local-ca.cer` w polu **Zaufany certyfikat CA** i zapisz ustawienia. Alternatywnie zaimportuj publiczny plik CA do zaufanych certyfikatów Windows, a pole CA pozostaw puste:

1. Uruchom `certmgr.msc` (magazyn bieżącego użytkownika).
2. Otwórz **Zaufane główne urzędy certyfikacji → Certyfikaty**, wybierz **Wszystkie zadania → Importuj** i wskaż `homelab-local-ca.cer`.
3. Potwierdź magazyn **Zaufane główne urzędy certyfikacji**. Import do komputera lokalnego przez `certlm.msc` wymaga uprawnień administratora.

Importuj wyłącznie publiczny plik `.cer`, nigdy PFX. Błąd nazwy hosta oznacza, że adres API nie pasuje do SAN certyfikatu; błąd łańcucha oznacza, że CA nie jest zaufany lub nie został poprawnie skonfigurowany. Nie usuwaj tych kontroli ani nie używaj obejścia akceptującego dowolny certyfikat. HTTP nie szyfruje komunikacji — do połączeń przez LAN używaj HTTPS.

## Budowanie wersji produkcyjnej

W terminalu Ridera lub PowerShell z .NET SDK 10:

```powershell
dotnet restore
dotnet build HomelabControlCenter.sln -c Release
dotnet publish HomelabControlCenter.sln -c Release -r win-x64 --self-contained true
```

Pliki aplikacji znajdą się w:

```text
HomelabControlCenter\bin\Release\net10.0-windows\win-x64\publish
```

## Instalator Inno Setup

1. Zainstaluj Inno Setup 6/7.
2. Uruchom z katalogu projektu:

```powershell
.\build-installer.ps1
```

Skrypt publikuje Release `win-x64`, znajduje `ISCC.exe` w `PATH` i typowych folderach Inno Setup oraz kompiluje `artifacts\installer\HomelabControlCenter-v1.1.1-win-x64-Setup.exe`. Definicja instalatora znajduje się w `installer\HomelabControlCenter.iss`. Instalacja tworzy wpis w **Aplikacje**, skrót w Menu Start, opcjonalny skrót na Pulpicie i deinstalator `unins000.exe`.

## Aplikacja mobilna

Pełny opis formatu QR, parowania, TLS, endpointów i WebSocket znajduje się w [`docs/MOBILE_PROTOCOL.md`](docs/MOBILE_PROTOCOL.md).

## Aktualizacje aplikacji

Domyślnie po uruchomieniu aplikacja sprawdza stabilne wydania z repozytorium
`DevLabStudy/HomelabControlCenter`. Wersje prerelease są ignorowane, chyba że
użytkownik włączy tę opcję w ustawieniach. Ręczne sprawdzanie jest dostępne przy
przycisku **Sprawdź aktualizacje**. Instalator jest pobierany do katalogu
tymczasowego, a aktualizacja nie rozpoczyna się, dopóki rozmiar i suma z
`SHA256SUMS.txt` nie zostaną zweryfikowane. Brak internetu, rate limit GitHub
albo niepełny Release są raportowane w UI bez zamykania aplikacji.

## Repozytoria

- Orbit Control: https://github.com/DevLabStudy/orbit
- Homelab Control Center: https://github.com/DevLabStudy/HomelabControlCenter
- Homelab Control Center Mobile: https://github.com/DevLabStudy/HomelabControlCenterMobile
- Kontakt i wsparcie: https://devlabstudy.ovh

## Licencja

Projekt jest rozwijany przez DevLabStudy.
