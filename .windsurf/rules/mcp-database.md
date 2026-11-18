---
trigger: always
---

# MCP Database — SportRentalHybrid

Projekt używa **PostgreSQL** jako głównej bazy danych. Połączenie i sekrety przekazywane są przez
**Azure Key Vault** (`DefaultAzureCredential`) lub lokalnie przez `dotnet user-secrets` / zmienne
środowiskowe — repozytorium jest **publiczne**, więc nigdy nie zapisuj connection stringów, nazw
prywatnych zasobów chmurowych ani haseł w kodzie, testach ani dokumentacji.

Pełny kontekst architektury i zasad projektu znajduje się w pliku **AGENTS.md** w katalogu głównym.
