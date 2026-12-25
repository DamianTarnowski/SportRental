using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Time
{
    /// <summary>
    /// Strefa czasowa dla Polski. Azure App Service oraz większość Linux hostów
    /// chodzą w UTC — `DateTime.ToLocalTime()` daje wtedy UTC (no-op), więc klient
    /// dostaje mail/SMS/UI z błędną godziną. Każdy user-facing timestamp idzie przez
    /// tę klasę. ID "Europe/Warsaw" działa na Linux+ICU; "Central European Standard Time"
    /// to fallback dla Windows/starych hostów.
    /// </summary>
    public static class PolishTimeZone
    {
        public static readonly TimeZoneInfo Instance = PolishRentalTime.Zone;

        public static DateTime Now => PolishRentalTime.NowLocal;

        public static DateTime Today => PolishRentalTime.TodayLocal;

        extension(TimeProvider clock)
        {
            public DateTime WarsawToday => FromUtc(clock.GetUtcNow().UtcDateTime).Date;
        }

        public static DateTime FromUtc(DateTime utc) => PolishRentalTime.FromUtc(utc);

        public static DateTime ToUtc(DateTime polishLocal) => PolishRentalTime.ToUtcLenient(polishLocal);
    }
}
