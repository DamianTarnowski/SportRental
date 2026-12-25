# Uwagi do RentSpot

Przyjmujemy zgłoszenia błędów, pomysły na usprawnienia i uwagi do architektury. Kod jest dostępny do oceny na warunkach [licencji projektu](LICENSE). Ze względu na pochodzenie praw do kodu autor nie włącza bezpośrednio zewnętrznych pull requestów. Zastosowania komercyjne opisuje [osobny dokument](COMMERCIAL_LICENSE.md).

## Zgłoszenia

1. Przejrzyj [otwarte zgłoszenia](https://github.com/DamianTarnowski/SportRental/issues). Jeżeli problem był już opisany, dodaj informację, w jakich warunkach udało się go powtórzyć.
2. Wybierz [zgłoszenie błędu](https://github.com/DamianTarnowski/SportRental/issues/new?template=bug_report.yml) lub [propozycję ulepszenia](https://github.com/DamianTarnowski/SportRental/issues/new?template=feature_request.yml).
3. Podaj rolę, ścieżkę ekranu, kroki, wynik i oczekiwane zachowanie. Przy uruchomieniu lokalnym przydadzą się identyfikator commita, system, wersje SDK .NET i PostgreSQL oraz przeglądarka.

W zgłoszeniu dotyczącym dostępności sprzętu podaj liczbę sztuk, przedziały czasowe oraz informację, czy wcześniejsze rezerwacje zostały zwrócone. Użyj danych przykładowych. Usuń ze zrzutów dane klientów i prywatne adresy dokumentów, płatności oraz kalendarzy.

Zgłoszenia dotyczące bezpieczeństwa przekazuj prywatnie, zgodnie z [SECURITY.md](SECURITY.md).

## Ocena techniczna

- [Szybki start](docs/QUICKSTART.md) zawiera polecenia dla PowerShell i Bash. Zaczynaj od osobnej, pustej bazy PostgreSQL.
- [Przewodnik programisty](doc/DEVELOPER_GUIDE.md) wskazuje pliki odpowiadające za poszczególne funkcje.
- [Przewodnik testowania](doc/TESTING_GUIDE.md) rozdziela testy lokalne, testy na bazie tymczasowej i próby z zewnętrznymi usługami.
