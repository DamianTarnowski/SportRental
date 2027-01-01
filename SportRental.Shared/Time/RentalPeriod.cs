using System.Globalization;

namespace SportRental.Shared.Time;

public sealed record RentalPeriodError(string Message);
public union RentalPeriodResult(RentalPeriod, RentalPeriodError);

/// <summary>
/// Pickup and return are entered in Warsaw time. Rates per day use the local
/// calendar, while hourly rentals and stock checks use elapsed UTC time.
/// </summary>
public sealed record RentalPeriod
{
    public const string InputFormat = "yyyy-MM-dd'T'HH:mm";
    public const string InvalidTime = "Wybrana godzina nie istnieje z powodu zmiany czasu. Wybierz inną godzinę.";
    public const string InvalidHours = "Wynajem godzinowy musi trwać od 1 do 24 godzin.";

    private RentalPeriod(DateTime startUtc, DateTime endUtc)
    {
        StartUtc = startUtc;
        EndUtc = endUtc;
    }

    public DateTime StartUtc { get; }
    public DateTime EndUtc { get; }
    public DateTime PickupLocal => PolishRentalTime.FromUtc(StartUtc);
    public DateTime ReturnLocal => PolishRentalTime.FromUtc(EndUtc);
    public int Days => PolishRentalTime.CalculateBillableDays(StartUtc, EndUtc);
    public int Hours => (int)Math.Ceiling((EndUtc - StartUtc).TotalHours);

    // The hour selector represents whole elapsed hours. An offer to switch
    // rates must never round or move either of the customer's chosen times.
    public bool FitsHourSelector() =>
        Hours is >= 1 and <= 24 && EndUtc - StartUtc == TimeSpan.FromHours(Hours);

    public static bool MatchesHourlyCharge(DateTime startUtc, DateTime endUtc, int? hours)
    {
        var duration = endUtc - startUtc;
        return hours is >= 1 and <= 24 && duration > TimeSpan.Zero &&
               duration <= TimeSpan.FromHours(24) && hours == (int)Math.Ceiling(duration.TotalHours);
    }

    public static readonly TimeOnly UsualPickup = new(9, 0);
    public static readonly TimeOnly UsualReturn = new(17, 0);

    /// <summary>Od jutra rano do pojutrza po południu. Używane, gdy nie znamy godzin sklepu.</summary>
    public static RentalPeriod? Usual(DateTime today) =>
        FromLocal(today.Date.AddDays(1) + UsualPickup.ToTimeSpan(), today.Date.AddDays(2) + UsualReturn.ToTimeSpan()) is RentalPeriod period ? period : null;

    public static RentalPeriodResult FromLocal(DateTime? pickup, DateTime? dropoff, bool hourly = false)
    {
        if (pickup is null || dropoff is null)
            return new RentalPeriodError("Wybierz datę i godzinę odbioru oraz zwrotu.");
        if (!PolishRentalTime.TryToUtc(pickup.Value, out var start) ||
            !PolishRentalTime.TryToUtc(dropoff.Value, out var end))
            return new RentalPeriodError(InvalidTime);
        if (end <= start)
            return new RentalPeriodError("Zwrot musi nastąpić po odbiorze sprzętu.");
        if (hourly && end - start > TimeSpan.FromHours(24))
            return new RentalPeriodError(InvalidHours);
        return new RentalPeriod(start, end);
    }

    public static RentalPeriodResult ByHours(DateTime? pickup, int hours) =>
        ByDuration(pickup, hours is >= 1 and <= 24 ? TimeSpan.FromHours(hours) : TimeSpan.Zero);

    public static RentalPeriodResult ByDuration(DateTime? pickup, TimeSpan duration)
    {
        if (pickup is null)
            return new RentalPeriodError("Wybierz datę i godzinę odbioru.");
        if (!PolishRentalTime.TryToUtc(pickup.Value, out var start))
            return new RentalPeriodError(InvalidTime);
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1) ||
            start > DateTime.MaxValue - duration)
            return new RentalPeriodError(InvalidHours);

        var end = start + duration;
        // The cart stores local wall-clock values. It cannot represent the first
        // occurrence of an autumn 02:xx distinct from the second one.
        if (PolishRentalTime.ToUtc(PolishRentalTime.FromUtc(end)) != end)
            return new RentalPeriodError("Godzina zwrotu wypada podczas zmiany czasu. Wybierz inną godzinę.");
        return new RentalPeriod(start, end);
    }

    public string HourlyLabel()
    {
        var elapsed = EndUtc - StartUtc;
        if (elapsed.Minutes == 0) return $"{Hours} godz.";
        var hours = (int)elapsed.TotalHours;
        var whole = hours == 0 ? "" : $"{hours} godz. ";
        return $"{whole}{elapsed.Minutes} min · opłata za {Hours} godz.";
    }

    public static RentalPeriodResult ForBooking(DateTime? pickup, DateTime? dropoff, DateTime nowUtc)
    {
        var result = FromLocal(pickup, dropoff);
        if (result is RentalPeriod period)
        {
            if (!PolishRentalTime.IsStartSafelyInFuture(period.StartUtc, nowUtc))
                return new RentalPeriodError("Zaplanuj odbiór co najmniej 2 minuty od teraz.");
            if (period.EndUtc - period.StartUtc > TimeSpan.FromDays(365))
                return new RentalPeriodError("Maksymalny okres wynajmu to 365 dni.");
        }
        return result;
    }

    public static string Format(DateTime value) => value.ToString(InputFormat, CultureInfo.InvariantCulture);

    // Blazor appends zero seconds to a minute-precision datetime-local value.
    // Accept that browser event representation without changing the URL format.
    public static DateTime? ParseInput(string? value) =>
        Parse(value is { Length: 19 } && value.EndsWith(":00", StringComparison.Ordinal) ? value[..16] : value);

    public string ToQueryString() =>
        $"pickup={Uri.EscapeDataString(Format(PickupLocal))}&returnAt={Uri.EscapeDataString(Format(ReturnLocal))}";

    public static DateTime? Parse(string? value) =>
        DateTime.TryParseExact(value, InputFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? local
            : null;
}
