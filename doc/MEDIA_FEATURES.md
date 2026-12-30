# Zarządzanie mediami, wariantami zdjęć i kodami kreskowymi — SportRental (RentSpot)

Opis przetwarzania obrazów, kadrowania po stronie przeglądarki, bezpiecznego przechowywania dokumentów PDF oraz generowania kodów kreskowych w platformie **SportRental**.

---

## Najważniejsze elementy

- **Lokalnie hostowane kadrowanie (`Croppie 2.6.5`):** Komponent `ImageCropper.razor` korzysta z wendorowanych plików `/lib/croppie/croppie.min.js` oraz `/lib/croppie/croppie.min.css` (zero zależności od zewnętrznych serwerów CDN).
- **Przetwarzanie obrazów (`Kadr`, Apache-2.0, bez bibliotek natywnych):** Serwis `ImageVariantService` automatycznie generuje zoptymalizowane warianty responsywne (`w400`, `w800`, `w1280` + oryginał) bez komercyjnych ograniczeń licencyjnych `SixLabors.ImageSharp`.
- **Responsywne obrazy (`srcset` / `sizes`) i pamięć podręczna:** Publiczne warianty zdjęć otrzymują nagłówek `Cache-Control: public, max-age=604800`, co minimalizuje transfer na urządzeniach mobilnych.
- **Odizolowane dokumenty prywatne (`_private` + podpisane tokeny):** Umowy najmu i faktury VAT nigdy nie są wystawiane jako publiczne pliki statyczne — dostęp odbywa się przez czasowo ograniczone tokeny kryptograficzne (`/api/private-files/{token}`).
- **Kody kreskowe Code 128 (`BarcodeGenerator`):** Etykiety sprzętowe i dokumenty wydania używają standardu **Code 128** (`BarcodeLib 3.0.2`). Kody QR są celowo wyłączone w interfejsie użytkownika ze względów bezpieczeństwa (ochrona przed phishingiem quishingowym).

---

## 1. Kadrowanie i przesyłanie zdjęć produktów

W panelu administracyjnym (`/admin/products` → dodawanie/edycja produktu) właściciel lub pracownik może:
1. **Wykadrować i obrócić zdjęcie przed wysyłką** w komponencie `ImageCropper.razor` (obsługa przybliżenia i obrotu o 90°, limit 8 MB, formaty `JPEG`, `PNG`, `WebP`).
2. **Pominąć kadrowanie** i przesłać oryginalny plik bezpośrednio.

Po przesłaniu do `POST /api/products/{id}/image`:
1. Walidowany jest rozmiar pliku, rozszerzenie oraz przynależność produktu do bieżącego tenanta (`X-Tenant-Id` / sesja partnera).
2. `ImageVariantService` oparty o **`Kadr`** dekoduje obraz, obraca go według EXIF, przelicza barwy na sRGB, usuwa metadane (także położenie), zachowuje proporcje i zapisuje warianty szerokości. Zdjęcia mniejszego niż wariant nie powiększa:
   - **`w400`** (400 px) — siatka katalogu i karty mobilne,
   - **`w800`** (800 px) — karty desktopowe i tablety,
   - **`w1280`** (1280 px) — widok szczegółów produktu (`/products/{id}`),
   - **`original`** — pełna rozdzielczość dla podglądu pełnoekranowego (lightbox).
3. Wszystkie warianty zapisywane są w `AzureBlobStorage` (na produkcji) lub `AppDataFileStorage` (w środowisku lokalnym/testowym) pod ścieżką `images/products/{tenantId}/{productId}/v{timestamp}/...`.

Dla wypożyczalni demonstracyjnych oraz produktów bez własnego zdjęcia aplikacja udostępnia lekkie, lokalne ilustracje wektorowe kategorii w `/images/demo/*.svg` (`narty.svg`, `snowboard.svg`, `rowery.svg`, `kajaki.svg`, `sup.svg`, `kaski.svg`, `buty.svg`, `akcesoria.svg`).

---

## 2. Izolacja prywatnych plików PDF (`_private`)

Magazyn plików rozróżnia zasoby publiczne od prywatnych dokumentów zawierających dane osobowe klientów (umowy najmu, protokoły, faktury VAT):

| Kategoria | Przykładowe prefiksy | Serwowanie i nagłówki HTTP |
|---|---|---|
| **Zasoby publiczne** | `images/products/*`, `images/tenants/*` | Statyczne `/files/images/...` (lub publiczny URL kontenera Blob) z `Cache-Control: public, max-age=604800`. |
| **Dokumenty prywatne** | `contracts/*`, `rentals/*`, `invoices/*` | Zapisywane w odizolowanym katalogu `_private` (bezpośrednie żądania `/files/_private/*` i `/files/contracts/*` zwracają `404 Not Found`). Udostępniane wyłącznie przez `/api/private-files/{token}` (`ITimeLimitedDataProtector`) z `Cache-Control: private, no-store`. |

Dodatkowo `AppDataFileStorage` normalizuje i weryfikuje pełną ścieżkę docelową (`Path.GetFullPath`), blokując wszelkie próby wyjścia poza katalog bazowy (`..`, zakodowane separatory ścieżek, strumienie NTFS).

---

## 3. Etykiety sprzętowe Code 128

W dialogu etykiet produktowych (`QrLabelsDialog.razor` — nazwa klasy zachowana ze względu na kompatybilność wsteczną tras/komponentów) oraz w module wydawania i zwrotu sprzętu (`/admin/equipment-handling`, `/admin/scanner`) generowane są wyłącznie jednowymiarowe kody kreskowe **Code 128** (`BarcodeGenerator`), przystosowane do czytników laserowych i kamery bez osadzania zewnętrznych URL-i w kodach matrycowych.

---

## 4. Konfiguracja limitów SignalR i uploadu

Ponieważ wykadrowany w przeglądarce obraz może zostać przekazany w obwodzie `InteractiveServer` jako strumień lub bufor, konfiguracja SignalR w `Program.cs` zwiększa dopuszczalny rozmiar komunikatu (`MaximumReceiveMessageSize = 10 * 1024 * 1024` — 10 MB).
