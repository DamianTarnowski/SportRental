using System.Text.Json;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Ai;

namespace SportRental.Admin.Services.Chat;

public sealed record ChatToolSpec(string Name, string Description, JsonElement ParametersSchema)
{
    public AIFunctionDeclaration ToAiFunctionDeclaration() =>
        AIFunctionFactory.CreateDeclaration(Name, Description, ParametersSchema);
}

/// <summary>
/// Statyczne definicje narzędzi dla asystenta AI (czat tekstowy przez <c>Ziarno</c> / MEAI oraz tryb głosowy Realtime):
///  - <see cref="Phase1Tools"/>: narzędzia zgłoszeń (report_bug, submit_feedback)
///  - <see cref="Phase2Tools"/>: narzędzia odczytu i zapisu z potwierdzeniem właściciela
///  - <see cref="All"/>: pojedyncze źródło prawdy (18 narzędzi) dla czatu i sesji WebRTC.
/// </summary>
public static class ChatToolDefinitions
{
    public static IReadOnlyList<ChatToolSpec> Phase1Tools { get; } =
    [
        Create(
            "report_bug",
            "Zapisuje zgłoszenie błędu od użytkownika do systemu. Używaj gdy użytkownik mówi że coś nie działa, " +
            "widzi błąd, wyjątek, dziwne zachowanie. Zbierz szczegóły zanim wywołasz: co próbował zrobić, " +
            "co się stało, jaki komunikat zobaczył. Po zapisie potwierdź że zgłoszenie trafiło do zespołu.",
            """
            {
              "type": "object",
              "properties": {
                "message": {
                  "type": "string",
                  "description": "Opis błędu z perspektywy użytkownika — krótki ale konkretny."
                },
                "severity": {
                  "type": "string",
                  "enum": ["low", "medium", "high"],
                  "description": "low = drobny UX, medium = niedogodność, high = blokuje pracę / utracone dane."
                }
              },
              "required": ["message"]
            }
            """),

        Create(
            "submit_feedback",
            "Zapisuje ogólny feedback użytkownika — pochwałę, sugestię, pomysł, pytanie. NIE używaj dla błędów " +
            "(do tego użyj report_bug). Po zapisie podziękuj i potwierdź że zespół to zobaczy.",
            """
            {
              "type": "object",
              "properties": {
                "message": {
                  "type": "string",
                  "description": "Treść feedbacku użytkownika."
                },
                "type": {
                  "type": "string",
                  "enum": ["general", "suggestion", "question", "praise"],
                  "description": "Kategoria: general = ogólnie, suggestion = sugestia ulepszenia, question = pytanie, praise = pochwała."
                }
              },
              "required": ["message"]
            }
            """)
    ];

    public static IReadOnlyList<ChatToolSpec> Phase2Tools { get; } =
    [
        Create(
            "get_today_rentals",
            "Zwraca listę wynajmów na dziś — czyli aktywnych rezerwacji których czas trwa, " +
            "kończy się dziś, lub zaczyna się dziś. Używaj gdy użytkownik pyta " +
            "'co mam dziś do wydania?', 'kto przychodzi po sprzęt?', 'jakie wynajmy są w toku?'. " +
            "Zwraca max 20 wynajmów posortowanych po dacie końca.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "get_product_status",
            "Sprawdza dostępność i szczegóły produktu (sprzętu) w katalogu. Akceptuje SKU " +
            "(dokładny kod kreskowy sprzętu) ALBO fragment nazwy produktu. Zwraca max 5 dopasowań " +
            "z liczbą dostępnych sztuk, ceną, kategorią. Używaj gdy user pyta 'czy jest rower X?', " +
            "'ile mam sztuk SKU ROW-001?', 'pokaż mi narty'. Gdy pada termin ('czy jutro mam wolne narty?'), " +
            "podaj pickup i return_at: pole inPeriod zawiera wtedy sztuki wolne przez cały okres i cenę za sztukę w taryfie dziennej i godzinowej, a shopClosed mówi, że sklep jest wtedy zamknięty.",
            """
            {
              "type": "object",
              "properties": {
                "sku_or_name": {
                  "type": "string",
                  "description": "SKU produktu albo fragment nazwy do wyszukania."
                },
                "pickup": { "type": "string", "description": "Odbiór, czas polski, RRRR-MM-DDTGG:MM (opcjonalnie, razem z return_at)." },
                "return_at": { "type": "string", "description": "Zwrot, czas polski, RRRR-MM-DDTGG:MM." }
              },
              "required": ["sku_or_name"]
            }
            """),

        Create(
            "get_customer_trust",
            "Pobiera poziom zaufania klienta (Verified / NoIssues / Watch / Restricted) " +
            "obliczany z ocen ze wszystkich wypożyczalni. Akceptuje email, telefon lub fragment imienia/nazwiska. " +
            "Zwraca max 3 dopasowania ze statystykami (liczba wynajmów, średnia ocen, incydenty). " +
            "Używaj gdy user pyta 'jaki ma trust ten klient?', 'czy klient X ma jakieś flagi?'.",
            """
            {
              "type": "object",
              "properties": {
                "query": {
                  "type": "string",
                  "description": "Email, telefon albo fragment imienia/nazwiska klienta."
                }
              },
              "required": ["query"]
            }
            """),

        Create(
            "count_active_rentals",
            "Zwraca szybkie statystyki wynajmów dla mojego tenanta: ile aktywnych, " +
            "ile draft, ile zakończonych dziś, ile zaczyna się dziś, ile w tym tygodniu. " +
            "Używaj gdy user pyta 'ile mam wynajmów?', 'jaki ruch w tym tygodniu?', 'jaki status?'.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "search_rentals",
            "Wyszukuje wynajmy po wielu kryteriach. Wszystkie parametry opcjonalne — możesz zawęzić " +
            "po kliencie (nazwisko / email / telefon), statusie (Active, Confirmed, Completed, " +
            "Cancelled, Draft), oknie czasowym (days_ahead = StartDate w ciągu N dni od teraz, " +
            "days_behind = EndDate nie starszy niż N dni). Zwraca max 15 wynajmów posortowanych " +
            "od najnowszego StartDate. Używaj gdy user pyta 'pokaż mi wynajmy klienta X', " +
            "'co miałem w zeszłym tygodniu?', 'pokaż mi szkice wynajmów'.",
            """
            {
              "type": "object",
              "properties": {
                "customer_query": { "type": "string", "description": "Fragment imienia, email lub telefonu klienta." },
                "status": { "type": "string", "enum": ["Draft", "Confirmed", "Active", "Completed", "Cancelled"] },
                "days_ahead": { "type": "integer", "description": "StartDate w ciągu N dni od teraz." },
                "days_behind": { "type": "integer", "description": "EndDate nie starszy niż N dni." }
              },
              "required": []
            }
            """),

        Create(
            "get_overdue_rentals",
            "Zwraca wynajmy zaległe — sprzęt który powinien być już zwrócony (EndDate w przeszłości) " +
            "ale klient go jeszcze nie oddał, ani wynajem nie został anulowany. KRYTYCZNE — " +
            "to potencjalnie utracone przychody albo zguby. Pokazuje klienta, telefon, ile dni po terminie. " +
            "Używaj gdy user pyta 'kto nie oddał?', 'jakie mam zaległości?', 'kogo wezwać?'.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "get_pending_actions",
            "Co użytkownik ma do zrobienia DZIŚ. Zwraca: ile wynajmów do wydania dziś, do zwrotu dziś, " +
            "ile szkiców (draft) do dokończenia, ile niepotwierdzonych SMS-ów u klientów, ile zaległych. " +
            "Używaj gdy user pyta 'co robić?', 'co mam dziś?', 'jakie zadania na teraz?'.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "get_revenue_summary",
            "Przychody z wynajmów za podany okres. Zwraca liczbę wynajmów, łączną kwotę, ile " +
            "zakończonych, ile w toku, średnią wartość. Używaj gdy user pyta 'ile zarobiłem?', " +
            "'jaki przychód w tym miesiącu?', 'przychód za ostatni tydzień'.",
            """
            {
              "type": "object",
              "properties": {
                "period": {
                  "type": "string",
                  "enum": ["today", "week", "month", "year"],
                  "description": "Okres: today=dzisiaj, week=ost. 7 dni, month=ost. 30 dni, year=ost. 365 dni."
                }
              },
              "required": []
            }
            """),

        Create(
            "get_customer_history",
            "Pełna historia klienta — wszystkie wynajmy + trust level + dane kontaktowe. " +
            "Akceptuje email, telefon lub fragment imienia. Zwraca dane klienta + max 15 ostatnich " +
            "wynajmów. Używaj gdy user pyta 'historia klienta X', 'co kiedyś brał Y?', " +
            "'pokaż wynajmy Damiana'.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Email, telefon albo imię/nazwisko klienta." }
              },
              "required": ["query"]
            }
            """),

        Create(
            "find_rental_by_sku",
            "Znajdź aktywny wynajem powiązany z konkretnym sprzętem po jego SKU/kodzie kreskowym. " +
            "Idealne gdy user mówi 'kto ma teraz ROW-001?' albo zeskanował kod sprzętu i chce wiedzieć " +
            "z kim to jest. Zwraca produkt + wszystkie aktywne wynajmy które go zawierają.",
            """
            {
              "type": "object",
              "properties": {
                "sku": { "type": "string", "description": "SKU/kod kreskowy sprzętu, dokładny." }
              },
              "required": ["sku"]
            }
            """),

        Create(
            "get_top_customers",
            "Najlepsi klienci po liczbie wynajmów lub łącznej wartości. by: rentals|revenue.",
            """
            {
              "type": "object",
              "properties": {
                "by": { "type": "string", "enum": ["rentals", "revenue"] },
                "limit": { "type": "integer", "description": "Max ile zwrócić (default 10, max 50)." }
              },
              "required": []
            }
            """),

        Create(
            "get_top_products",
            "Sprzęt wypożyczany najczęściej w ostatnich N dniach: nazwa, SKU, ile sztuk i w ilu wynajmach. " +
            "Używaj, gdy user pyta 'co schodzi najlepiej?', 'jaki sprzęt jest najpopularniejszy?'.",
            """
            {
              "type": "object",
              "properties": {
                "days": { "type": "integer", "description": "Okno dni (default 30, max 365)." },
                "limit": { "type": "integer", "description": "Max ile zwrócić (default 10, max 30)." }
              },
              "required": []
            }
            """),

        Create(
            "get_visibility",
            "Jak klienci znajdują ten sklep: adres publicznej strony, czy jest pokazywana w Google, ChatGPT i innych asystentach, " +
            "czego brakuje w ofercie, ile osób weszło z wyszukiwarek, AI i reklam oraz co da się zrobić w panelu. " +
            "Używaj zawsze, gdy user pyta o Google, ChatGPT, pozycjonowanie, reklamę, stronę sklepu albo 'czemu nikt mnie nie znajduje?'.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "get_goods_status",
            "Towary na sprzedaż (np. woski, smary), a nie sprzęt do wypożyczenia: cena, stan magazynowy, widoczność dla klientów. " +
            "Bez query zwraca całą ofertę. Używaj, gdy user pyta 'ile mam wosków?', 'czego brakuje na sprzedaż?', 'ile kosztuje skrobak?'.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Fragment nazwy, producenta albo kategorii (opcjonalnie)." }
              },
              "required": []
            }
            """),

        Create(
            "get_goods_orders",
            "Zamówienia towarów (sprzedaż): ile czeka na wysłanie, przygotowanie i odbiór oraz ostatnie zamówienia z pozycjami. " +
            "Używaj, gdy user pyta 'co mam wysłać?', 'czy ktoś kupił wosk?', 'jakie zamówienia czekają?'.",
            """
            {
              "type": "object",
              "properties": {
                "only_open": { "type": "boolean", "description": "true = tylko niezakończone (default), false = także zakończone i zwrócone." }
              },
              "required": []
            }
            """),

        Create(
            "add_goods",
            "Dodaje nowy towar na sprzedaż. Pierwsze wywołanie z confirm=false. Cenę i liczbę sztuk podaje user, nie zgaduj ich. " +
            "Nowy towar jest ukryty przed klientami, chyba że user poprosi o pokazanie go od razu.",
            """
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "description": "Nazwa z producentem i gramaturą lub rozmiarem, np. 'Wosk Swix PS7 60 g'." },
                "price": { "type": "number", "description": "Cena brutto za sztukę w PLN." },
                "stock": { "type": "integer", "description": "Ile sztuk jest na stanie." },
                "producer": { "type": "string" },
                "category": { "type": "string", "description": "np. Woski" },
                "description": { "type": "string", "description": "2-3 zdania dla klienta. Tylko to, co wiadomo o towarze." },
                "visible": { "type": "boolean", "description": "true = klienci widzą od razu." },
                "confirm": { "type": "boolean", "description": "false = podgląd, true = zapis po zgodzie." }
              },
              "required": ["name", "price", "stock"]
            }
            """),

        Create(
            "change_goods",
            "Zmienia cenę, liczbę sztuk albo widoczność towaru na sprzedaż. Pierwsze wywołanie z confirm=false. " +
            "Dostawa lub ubytek to stock_change (np. 10 albo -2), a wynik spisu z natury to stock.",
            """
            {
              "type": "object",
              "properties": {
                "goods": { "type": "string", "description": "Id towaru albo fragment nazwy." },
                "price": { "type": "number", "description": "Nowa cena brutto w PLN." },
                "stock": { "type": "integer", "description": "Nowa liczba sztuk na stanie." },
                "stock_change": { "type": "integer", "description": "O ile zmienić stan." },
                "visible": { "type": "boolean", "description": "true = pokaż klientom, false = ukryj." },
                "confirm": { "type": "boolean", "description": "false = podgląd, true = zapis po zgodzie." }
              },
              "required": ["goods"]
            }
            """),

        Create(
            "get_employee_list",
            "Lista pracowników wypożyczalni + oczekujące zaproszenia.",
            """
            {
              "type": "object",
              "properties": {},
              "required": []
            }
            """),

        Create(
            "forecast_demand",
            "Forecast: porównuje liczbę wynajmów z ostatniego okna N dni vs poprzednie N dni " +
            "i szacuje trend. Opcjonalnie filter po nazwie produktu/SKU.",
            """
            {
              "type": "object",
              "properties": {
                "product_query": { "type": "string", "description": "Fragment nazwy/SKU sprzętu (opcjonalne)." },
                "days": { "type": "integer", "description": "Okno dni (default 30, max 90)." }
              },
              "required": []
            }
            """),

        Create(
            "update_customer_notes",
            "Dopisuje notatkę do profilu klienta. Pierwsze wywołanie z confirm=false. " +
            "Mode: append (dopisz na końcu) lub replace.",
            """
            {
              "type": "object",
              "properties": {
                "customer_id_or_email": { "type": "string", "description": "Guid id ALBO email/telefon." },
                "notes": { "type": "string", "description": "Treść notatki." },
                "mode": { "type": "string", "enum": ["append", "replace"], "description": "append (default) / replace." },
                "confirm": { "type": "boolean", "description": "false = preview, true = wykonaj." }
              },
              "required": ["customer_id_or_email", "notes"]
            }
            """),

        Create(
            "mark_rental_returned",
            "Oznacz wynajem jako zwrócony (Status → Completed, ReturnedAtUtc → teraz). " +
            "Pierwsze wywołanie z confirm=false. condition: ok / damaged / lost.",
            """
            {
              "type": "object",
              "properties": {
                "rental_id": { "type": "string", "description": "Guid wynajmu." },
                "condition": { "type": "string", "enum": ["ok", "damaged", "lost"] },
                "return_notes": { "type": "string", "description": "Opcjonalne notatki ze zwrotu." },
                "confirm": { "type": "boolean", "description": "false = preview, true = wykonaj." }
              },
              "required": ["rental_id"]
            }
            """),

        Create(
            "send_reminder_sms",
            "Wyślij SMS-em przypomnienie do klienta z konkretnego wynajmu. Pierwsze wywołanie z confirm=false. " +
            "Default treść: 'Cześć [imię], przypominamy o zwrocie sprzętu do [data]'.",
            """
            {
              "type": "object",
              "properties": {
                "rental_id": { "type": "string", "description": "Guid wynajmu (numer telefonu pobierzemy z klienta)." },
                "custom_message": { "type": "string", "description": "Opcjonalne — własna treść (max 320 znaków)." },
                "confirm": { "type": "boolean", "description": "false = preview, true = wyślij." }
              },
              "required": ["rental_id"]
            }
            """)
    ];

    public static IReadOnlyList<ChatToolSpec> BaseTools { get; } =
        Phase1Tools.Concat(Phase2Tools).ToArray();

    public static IReadOnlyList<ChatToolSpec> GeneratedTools { get; } =
        SportRentalGeneratedTools.ZiarnoTools()
            .Select(static fn => new ChatToolSpec(fn.Name, fn.Description, fn.JsonSchema))
            .ToArray();

    public static IReadOnlyList<ChatToolSpec> All { get; } =
        BaseTools.Concat(GeneratedTools).ToArray();

    public static IReadOnlyList<AITool> AllDeclarations { get; } =
        All.Select(static t => (AITool)t.ToAiFunctionDeclaration()).ToArray();

    private static ChatToolSpec Create(string name, string description, string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return new ChatToolSpec(name, description, doc.RootElement.Clone());
    }
}
