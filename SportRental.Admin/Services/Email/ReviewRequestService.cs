using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Concurrency;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Email
{
    /// <summary>
    /// Po zakończeniu wynajmu (Status=Completed) wysyła do klienta maksymalnie trzy
    /// prośby o wystawienie opinii: +24h, +3d, +7d od zakończenia.
    /// Przestaje wysyłać jeśli:
    ///   - klient zostawił już opinię (RentalReview dla RentalId),
    ///   - klient zrezygnował (Customer.ReviewEmailsOptOut = true),
    ///   - wysłano już 3 prośby.
    /// </summary>
    public class ReviewRequestService : IHostedService, IDisposable
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ReviewRequestService> _logger;
        private readonly SemaphoreSlim _runLock = new(1, 1);
        private Timer? _timer;
        private volatile bool _stopping;

        public ReviewRequestService(IServiceScopeFactory scopeFactory, ILogger<ReviewRequestService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        public const string JobLockName = "review-requests";

        // Odstępy od zakończenia wynajmu — kolejne próby.
        private static readonly TimeSpan[] Offsets =
        {
            TimeSpan.FromHours(24),
            TimeSpan.FromDays(3),
            TimeSpan.FromDays(7)
        };

        // Jak długo po ostatniej próbie (cooldown) czekamy przed kolejną — zapobiega
        // wysłaniu dwóch przypomnień obok siebie, gdy serwis wystartuje z opóźnieniem.
        private static readonly TimeSpan MinIntervalBetweenRequests = TimeSpan.FromHours(12);

        // Tick co godzinę — nie ma sensu częściej; progi są liczone w godzinach/dniach.
        private static readonly TimeSpan TickInterval = TimeSpan.FromHours(1);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _stopping = false;
            _logger.LogInformation("Serwis próśb o opinie został uruchomiony");
            _timer = new Timer(OnTimerTick, null, TimeSpan.FromMinutes(2), TickInterval);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            _logger.LogInformation("Serwis próśb o opinie został zatrzymany");
            _timer?.Change(Timeout.Infinite, 0);
            return Task.CompletedTask;
        }

        private void OnTimerTick(object? state)
        {
            if (_stopping) return;
            _ = RunTickSafeAsync();
        }

        private async Task RunTickSafeAsync()
        {
            if (!_runLock.Wait(0))
            {
                _logger.LogDebug("Pominięto nakładający się przebieg serwisu próśb o opinie");
                return;
            }

            try
            {
                if (_stopping) return;

                using var scope = _scopeFactory.CreateScope();
                var jobLock = scope.ServiceProvider.GetService<IPostgresJobLock>();
                await using var distributedLock = jobLock is not null
                    ? await jobLock.TryAcquireAsync(JobLockName)
                    : null;
                if (jobLock is not null && distributedLock is null)
                {
                    return;
                }

                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
                var emailSender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
                var protectorProvider = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                var surveyTokenService = scope.ServiceProvider.GetRequiredService<IReviewSurveyTokenService>();

                var adminBaseUrl = ClientAppUrlResolver.ResolveApplicationBaseUrl(config, defaultFallback: string.Empty);
                var clientBaseUrl = ClientAppUrlResolver.Resolve(config, adminBaseUrl);

                await using var db = await dbFactory.CreateDbContextAsync();
                db.EnableSystemCrossTenantAccess();
                await ProcessAsync(db, emailSender, protectorProvider, surveyTokenService, adminBaseUrl, clientBaseUrl);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd w serwisie próśb o opinie");
            }
            finally
            {
                _runLock.Release();
            }
        }

        internal async Task ProcessAsync(
            ApplicationDbContext db,
            IEmailSender emailSender,
            IDataProtectionProvider protectorProvider,
            IReviewSurveyTokenService surveyTokenService,
            string adminBaseUrl,
            string clientBaseUrl)
        {
            var now = DateTime.UtcNow;
            var earliest = now - Offsets.Last() - TimeSpan.FromDays(1);

            // Demo tenanty pomijamy w całości (analogicznie do RentalReminderService), aby nigdy nie wysłać
            // realnych e-maili do syntetycznych rekordów piaskownicy demonstracyjnej.
            var demoTenantIds = (await db.Tenants.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(t => t.IsDemo)
                .Select(t => t.Id)
                .ToListAsync())
                .ToHashSet();

            // Kandydaci: zakończone wynajmy w ostatnich ~8 dniach, klient z e-mailem i bez opt-out,
            // jeszcze nie wysłano 3 próśb, jeszcze nie ma opinii.
            var rentals = (await db.Rentals.IgnoreQueryFilters()
                .Include(r => r.Customer)
                .Where(r => r.Status == RentalStatus.Completed
                         && r.ReturnedAtUtc != null
                         && r.ReturnedAtUtc >= earliest
                         && r.ReviewRequestCount < Offsets.Length
                         && r.Customer != null
                         && r.Customer.Email != null
                         && !r.Customer.ReviewEmailsOptOut)
                .ToListAsync())
                .Where(r => !demoTenantIds.Contains(r.TenantId))
                .ToList();

            if (rentals.Count == 0) return;

            var rentalIds = rentals.Select(r => r.Id).ToList();
            var reviewed = await db.RentalReviews.IgnoreQueryFilters()
                .Where(rv => rentalIds.Contains(rv.RentalId))
                .Select(rv => rv.RentalId)
                .ToListAsync();
            var reviewedSet = reviewed.ToHashSet();

            var protector = protectorProvider.CreateProtector("ReviewOptOut");
            var sent = 0;

            foreach (var rental in rentals)
            {
                if (reviewedSet.Contains(rental.Id)) continue;

                // Sprawdź czy kolejna próba jest już należna.
                var returnedAt = rental.ReturnedAtUtc!.Value;
                var nextIdx = rental.ReviewRequestCount;
                if (nextIdx >= Offsets.Length) continue;

                var dueAt = returnedAt + Offsets[nextIdx];
                if (now < dueAt) continue;

                if (rental.LastReviewRequestSentAtUtc is DateTime last && now - last < MinIntervalBetweenRequests)
                {
                    continue;
                }

                try
                {
                    var token = protector.Protect(rental.Customer!.Id.ToString("N"));
                    var optOutUrl = string.IsNullOrEmpty(clientBaseUrl)
                        ? string.Empty
                        : $"{clientBaseUrl}/reviews/opt-out?token={Uri.EscapeDataString(token)}";

                    var surveyToken = surveyTokenService.Generate(rental.Id);
                    var surveyUrl = string.IsNullOrEmpty(adminBaseUrl)
                        ? string.Empty
                        : $"{adminBaseUrl}/ankieta/{rental.Id:D}?t={Uri.EscapeDataString(surveyToken)}";

                    var body = BuildBody(rental, surveyUrl, optOutUrl);
                    await emailSender.SendEmailAsync(
                        rental.Customer.Email!,
                        "Podziel się opinią o wypożyczeniu",
                        body);

                    rental.ReviewRequestCount++;
                    rental.LastReviewRequestSentAtUtc = now;
                    db.Rentals.Update(rental);
                    await db.SaveChangesAsync();

                    sent++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Błąd podczas wysyłki prośby o opinię dla wynajmu {RentalId}", rental.Id);
                }
            }

            if (sent > 0)
            {
                _logger.LogInformation("Wysłano {Count} prośby o opinie", sent);
            }
        }

        private static string BuildBody(Rental rental, string surveyUrl, string optOutUrl)
        {
            var ctaBlock = string.IsNullOrEmpty(surveyUrl)
                ? string.Empty
                : $"<p><a href=\"{surveyUrl}\" style=\"display:inline-block;padding:10px 18px;background:#C83645;color:#fff;text-decoration:none;border-radius:6px;font-weight:600;\">Wystaw opinię</a></p>";

            var optOutBlock = string.IsNullOrEmpty(optOutUrl)
                ? string.Empty
                : $"<p style=\"font-size:12px;color:#595959;\">Jeśli nie chcesz otrzymywać takich wiadomości, <a href=\"{optOutUrl}\">zrezygnuj</a>.</p>";

            return $@"
                <p>Dzień dobry,</p>
                <p>dziękujemy za skorzystanie z naszego wypożyczenia. Twoja opinia pomaga nam i innym klientom.</p>
                {ctaBlock}
                <p>Pozdrawiamy,<br/>Zespół RentSpot</p>
                {optOutBlock}";
        }

        public void Dispose()
        {
            _stopping = true;
            _timer?.Dispose();
            _runLock.Dispose();
        }
    }
}
