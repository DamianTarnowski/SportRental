using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Spectre.Console;

var configuration = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.Development.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

var connectionStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var connSection = configuration.GetSection("ConnectionStrings");
foreach (var child in connSection.GetChildren())
{
    if (!string.IsNullOrWhiteSpace(child.Value) && !child.Value.StartsWith("<", StringComparison.Ordinal))
    {
        var csb = new NpgsqlConnectionStringBuilder(child.Value);
        const string roOption = "-c default_transaction_read_only=on";
        csb.Options = string.IsNullOrWhiteSpace(csb.Options)
            ? roOption
            : $"{csb.Options} {roOption}";
        connectionStrings[child.Key] = csb.ConnectionString;
    }
}

if (connectionStrings.Count == 0)
{
    AnsiConsole.MarkupLine("[red]Brak skonfigurowanych połączeń PostgreSQL.[/]");
    AnsiConsole.MarkupLine("[yellow]Skopiuj appsettings.json do lokalnego appsettings.Development.json (gitignored) lub ustaw ConnectionStrings__sr_dev.[/]");
    return;
}

var queryHistory = new List<QueryHistoryEntry>();

AnsiConsole.Write(new FigletText("DB Tool").Color(Color.Blue));
AnsiConsole.MarkupLine("[grey]SportRental Read-Only PostgreSQL Explorer[/]\n");

var database = AnsiConsole.Prompt(
    new SelectionPrompt<string>()
        .Title("[yellow]Wybierz profil bazy danych:[/]")
        .AddChoices(connectionStrings.Keys));

var connectionString = connectionStrings[database];

await AnsiConsole.Status()
    .StartAsync($"[yellow]Łączę z bazą {Markup.Escape(database)} (READ ONLY)...[/]", async _ =>
    {
        await using var conn = await OpenReadOnlyConnectionAsync(connectionString);
        AnsiConsole.MarkupLine($"[green]Połączono w trybie READ ONLY z bazą:[/] [cyan]{Markup.Escape(conn.Database)}[/]");
    });

while (true)
{
    var choice = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("\n[yellow]Wybierz operację:[/]")
            .AddChoices(
                "Lista tabel",
                "Wykonaj zapytanie SELECT",
                "Szybkie statystyki",
                "Historia zapytań",
                "Eksportuj ostatni wynik do CSV",
                "Zmień profil bazy danych",
                "Wyjście"));

    if (choice == "Wyjście")
    {
        break;
    }

    try
    {
        await using var conn = await OpenReadOnlyConnectionAsync(connectionString);

        switch (choice)
        {
            case "Lista tabel":
                await ShowTablesAsync(conn);
                break;

            case "Wykonaj zapytanie SELECT":
                await ExecuteQueryAsync(conn, queryHistory);
                break;

            case "Szybkie statystyki":
                await ShowStatisticsAsync(conn);
                break;

            case "Historia zapytań":
                ShowHistory(queryHistory);
                break;

            case "Eksportuj ostatni wynik do CSV":
                await ExportToCsvAsync(conn, queryHistory);
                break;

            case "Zmień profil bazy danych":
                database = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("[yellow]Wybierz nowy profil bazy:[/]")
                        .AddChoices(connectionStrings.Keys));
                connectionString = connectionStrings[database];
                AnsiConsole.MarkupLine($"[green]Przełączono na:[/] [cyan]{Markup.Escape(database)}[/]");
                break;
        }
    }
    catch (Exception ex)
    {
        AnsiConsole.WriteException(ex, ExceptionFormats.ShortenEverything);
    }
}

static async Task<NpgsqlConnection> OpenReadOnlyConnectionAsync(string connStr)
{
    var conn = new NpgsqlConnection(connStr);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY;", conn);
    await cmd.ExecuteNonQueryAsync();
    return conn;
}

static ValidationResult ValidateReadOnlySelect(string? query)
{
    if (string.IsNullOrWhiteSpace(query))
        return ValidationResult.Error("[red]Zapytanie nie może być puste.[/]");

    var trimmed = query.Trim().TrimEnd(';').Trim();
    if (string.IsNullOrWhiteSpace(trimmed))
        return ValidationResult.Error("[red]Zapytanie nie może być puste.[/]");

    if (trimmed.Contains(';'))
        return ValidationResult.Error("[red]Wielokrotne instrukcje SQL (średnik wewnątrz zapytania) są zablokowane.[/]");

    if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        return ValidationResult.Error("[red]Dozwolone są wyłącznie pojedyncze zapytania SELECT.[/]");

    if (Regex.IsMatch(
            trimmed,
            @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|TRUNCATE|CREATE|GRANT|REVOKE|COPY|CALL|DO|FOR\s+UPDATE|FOR\s+SHARE|pg_terminate_backend|pg_cancel_backend|set_config)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
    {
        return ValidationResult.Error("[red]Zapytanie zawiera niedozwoloną klauzulę modyfikującą, blokującą lub administracyjną.[/]");
    }

    return ValidationResult.Success();
}

static async Task ShowTablesAsync(NpgsqlConnection conn)
{
    const string sql = @"
        SELECT table_name,
               (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = t.table_name) AS column_count
        FROM information_schema.tables t
        WHERE table_schema = 'public'
        ORDER BY table_name";

    await using var tx = await conn.BeginTransactionAsync();
    await using (var roCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
    {
        await roCmd.ExecuteNonQueryAsync();
    }

    await using var cmd = new NpgsqlCommand(sql, conn, tx);
    await using var reader = await cmd.ExecuteReaderAsync();

    var table = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn("[yellow]Tabela[/]")
        .AddColumn("[yellow]Kolumny[/]");

    var count = 0;
    while (await reader.ReadAsync())
    {
        count++;
        table.AddRow(
            $"[cyan]{Markup.Escape(reader.GetString(0))}[/]",
            reader.GetInt64(1).ToString());
    }

    await reader.CloseAsync();
    await tx.RollbackAsync();

    AnsiConsole.WriteLine();
    AnsiConsole.Write(table);
    AnsiConsole.MarkupLine($"\n[green]Znaleziono {count} tabel[/]");
}

static async Task ExecuteQueryAsync(NpgsqlConnection conn, List<QueryHistoryEntry> history)
{
    var rawSql = AnsiConsole.Prompt(
        new TextPrompt<string>("[yellow]Wpisz zapytanie SQL (SELECT):[/]")
            .PromptStyle("green")
            .ValidationErrorMessage("[red]Nieprawidłowe zapytanie[/]")
            .Validate(ValidateReadOnlySelect));

    var cleanSql = rawSql.Trim().TrimEnd(';').Trim();
    history.Add(new QueryHistoryEntry(DateTime.Now, cleanSql));

    await AnsiConsole.Status()
        .StartAsync("[yellow]Wykonuję zapytanie w transakcji READ ONLY...[/]", async _ =>
        {
            await using var tx = await conn.BeginTransactionAsync();
            await using (var roCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
            {
                await roCmd.ExecuteNonQueryAsync();
            }

            await using var cmd = new NpgsqlCommand(cleanSql, conn, tx) { CommandTimeout = 30 };
            await using var reader = await cmd.ExecuteReaderAsync();

            var table = new Table().Border(TableBorder.Rounded);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                table.AddColumn($"[yellow]{Markup.Escape(reader.GetName(i))}[/]");
            }

            var rowCount = 0;
            const int maxRows = 100;
            while (await reader.ReadAsync() && rowCount < maxRows)
            {
                var values = new string[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    values[i] = reader.IsDBNull(i)
                        ? "[grey]NULL[/]"
                        : Markup.Escape(reader.GetValue(i)?.ToString() ?? string.Empty);
                }

                table.AddRow(values);
                rowCount++;
            }

            await reader.CloseAsync();
            await tx.RollbackAsync();

            AnsiConsole.WriteLine();
            AnsiConsole.Write(table);
            AnsiConsole.MarkupLine($"\n[green]Wyświetlono {rowCount} wierszy[/]" +
                (rowCount >= maxRows ? " [yellow](limit 100)[/]" : string.Empty));
        });
}

static async Task ShowStatisticsAsync(NpgsqlConnection conn)
{
    var queries = new Dictionary<string, string>
    {
        ["Produkty"] = "SELECT COUNT(*) FROM \"Products\"",
        ["Tenanci"] = "SELECT COUNT(*) FROM \"Tenants\"",
        ["Klienci"] = "SELECT COUNT(*) FROM \"Customers\"",
        ["Wynajmy"] = "SELECT COUNT(*) FROM \"Rentals\"",
        ["Aktywne Holds"] = "SELECT COUNT(*) FROM \"ReservationHolds\" WHERE \"ExpiresAtUtc\" > NOW()"
    };

    var table = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn("[yellow]Tabela[/]")
        .AddColumn("[yellow]Liczba[/]");

    await using var tx = await conn.BeginTransactionAsync();
    await using (var roCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
    {
        await roCmd.ExecuteNonQueryAsync();
    }

    foreach (var (label, sql) in queries)
    {
        try
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            var result = await cmd.ExecuteScalarAsync();
            table.AddRow($"[cyan]{Markup.Escape(label)}[/]", $"[green]{Markup.Escape(result?.ToString() ?? "0")}[/]");
        }
        catch
        {
            table.AddRow($"[cyan]{Markup.Escape(label)}[/]", "[red]Błąd[/]");
        }
    }

    await tx.RollbackAsync();

    AnsiConsole.WriteLine();
    AnsiConsole.Write(table);
}

static void ShowHistory(List<QueryHistoryEntry> history)
{
    if (history.Count == 0)
    {
        AnsiConsole.MarkupLine("\n[yellow]Brak historii zapytań[/]");
        return;
    }

    AnsiConsole.WriteLine();
    foreach (var entry in history.TakeLast(20))
    {
        AnsiConsole.MarkupLine($"[grey]{entry.Timestamp:yyyy-MM-dd HH:mm:ss} | {Markup.Escape(entry.Sql)}[/]");
    }

    AnsiConsole.MarkupLine($"\n[green]Wyświetlono {Math.Min(20, history.Count)} z {history.Count} zapytań[/]");
}

static async Task ExportToCsvAsync(NpgsqlConnection conn, List<QueryHistoryEntry> history)
{
    if (history.Count == 0)
    {
        AnsiConsole.MarkupLine("\n[yellow]Brak historii — najpierw wykonaj zapytanie SELECT.[/]");
        return;
    }

    var lastQuery = history[^1].Sql;
    AnsiConsole.MarkupLine($"\n[grey]Ostatnie zapytanie:[/] [cyan]{Markup.Escape(lastQuery)}[/]");

    if (!AnsiConsole.Confirm("Eksportować wyniki tego zapytania do pliku CSV?"))
        return;

    var fileName = $"export_{DateTime.Now:yyyyMMdd_HHmmss}.csv";

    await AnsiConsole.Status()
        .StartAsync("[yellow]Eksportuję do CSV...[/]", async _ =>
        {
            await using var tx = await conn.BeginTransactionAsync();
            await using (var roCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
            {
                await roCmd.ExecuteNonQueryAsync();
            }

            await using var cmd = new NpgsqlCommand(lastQuery, conn, tx) { CommandTimeout = 30 };
            await using var reader = await cmd.ExecuteReaderAsync();

            var csv = new StringBuilder();
            var headers = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                headers[i] = FormatCsvCell(reader.GetName(i));
            }
            csv.AppendLine(string.Join(",", headers));

            var rowCount = 0;
            while (await reader.ReadAsync())
            {
                var values = new string[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var raw = reader.IsDBNull(i) ? string.Empty : reader.GetValue(i)?.ToString() ?? string.Empty;
                    values[i] = FormatCsvCell(raw);
                }
                csv.AppendLine(string.Join(",", values));
                rowCount++;
            }

            await reader.CloseAsync();
            await tx.RollbackAsync();

            await File.WriteAllTextAsync(fileName, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            AnsiConsole.MarkupLine($"\n[green]Wyeksportowano {rowCount} wierszy do:[/] [cyan]{Markup.Escape(fileName)}[/]");
        });
}

static string FormatCsvCell(string value)
{
    if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
    {
        var isPlainNumber = value[0] is '-' or '+' &&
                            decimal.TryParse(
                                value,
                                System.Globalization.NumberStyles.Number,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out _);
        if (!isPlainNumber)
        {
            value = "'" + value;
        }
    }

    return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}

internal sealed record QueryHistoryEntry(DateTime Timestamp, string Sql);
