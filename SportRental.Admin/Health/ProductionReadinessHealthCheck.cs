using Microsoft.Extensions.Diagnostics.HealthChecks;
using SportRental.Admin.Services.Operations;

namespace SportRental.Admin.Health;

/// <summary>
/// Sonda gotowości operacyjnej dla <c>/health/ready</c>.
/// W środowiskach nieprodukcyjnych (<c>Development</c>, <c>Testing</c>) zawsze zwraca <see cref="HealthStatus.Healthy"/>.
/// W <c>Production</c> zwraca <see cref="HealthStatus.Healthy"/> przy pełnej konfiguracji komercyjnej,
/// albo <see cref="HealthStatus.Degraded"/> (nadal HTTP 200 OK bez ujawniania sekretów), gdy na start
/// pozostają otwarte ostrzeżenia konfiguracyjne (np. niekompletne dane Operatora lub tryb testowy Stripe).
/// </summary>
public sealed class ProductionReadinessHealthCheck(
    IConfiguration configuration,
    IHostEnvironment environment) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!environment.IsProduction())
        {
            return Task.FromResult(HealthCheckResult.Healthy("Non-production environment"));
        }

        var report = ProductionReadinessAudit.Evaluate(configuration, environment);
        if (report.IsReadyForCommercialTraffic)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Production configuration complete"));
        }

        var warningCodes = report.Findings
            .Where(f => string.Equals(f.Severity, "Warning", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Code)
            .ToArray();

        return Task.FromResult(HealthCheckResult.Degraded(
            $"Pending commercial go-live configuration: {string.Join(", ", warningCodes)}"));
    }
}
