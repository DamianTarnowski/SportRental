# Informacja archiwalna — hosting klienta WebAssembly

> [!IMPORTANT]
> **Dokument historyczny (DEPRECATED).**
> Od czasu migracji na **`.NET 11`** i natywny **Blazor Web App** (`AddInteractiveServerComponents()` + `AddInteractiveWebAssemblyComponents()`), projekt `SportRental.Client` jest kompilowany i serwowany bezpośrednio przez zunifikowany host **`SportRental.Admin`** w trybie **`InteractiveAuto`** (na głównych ścieżkach `/products`, `/cart`, `/checkout`, `/map` itd., z bezpiecznymi przekierowaniami ze starych adresów `/_client/*`).
>
> Nie należy publikować `SportRental.Client` jako osobnej aplikacji Azure Static Web Apps ani osobnego App Service.

Aktualna procedura wdrożenia całej platformy jednym poleceniem `dotnet publish SportRental.Admin -c Release --runtime linux-x64 --self-contained false` znajduje się w pliku [doc/AZURE_DEPLOYMENT.md](doc/AZURE_DEPLOYMENT.md).
