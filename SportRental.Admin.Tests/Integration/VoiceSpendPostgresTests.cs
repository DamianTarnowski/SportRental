using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Components.Pages.Admin;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class VoiceSpendPostgresTests(PostgresFixture pg)
{
    private const string Usage = """
        {
          "total_tokens": 2200, "input_tokens": 1700, "output_tokens": 500,
          "input_token_details": { "text_tokens": 1200, "audio_tokens": 500, "cached_tokens": 800, "cached_tokens_details": { "text_tokens": 600, "audio_tokens": 200 } },
          "output_token_details": { "text_tokens": 100, "audio_tokens": 400 }
        }
        """;

    [Fact]
    public void VoiceUsage_SeparatesCacheFromTextAndAudio()
    {
        using var usage = JsonDocument.Parse(Usage);
        using var broken = JsonDocument.Parse("""{ "input_token_details": { "text_tokens": -5, "audio_tokens": "dużo" }, "output_token_details": null }""");

        var used = VoiceUsage.Read(usage.RootElement);

        used.Should().Be(new VoiceUsage(TextInput: 600, AudioInput: 300, CachedInput: 800, TextOutput: 100, AudioOutput: 400));
        used.CostUsd.Should().Be(0.04032m);
        VoiceUsage.Read(broken.RootElement).Should().Be(default(VoiceUsage));
        VoiceUsage.Read(default).Should().Be(default(VoiceUsage));
    }

    [Fact]
    public async Task VoiceConversationCountsTowardsTheShopLimit_AndEndsWhenItIsUsedUp()
    {
        await pg.ResetDataAsync();
        var (tenant, user) = (Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = tenant, Name = "Wypożyczalnia Głos", AiDailyBudgetUsd = 0.06m, AiMonthlyBudgetUsd = 5m });
            await db.SaveChangesAsync();
        }
        var settings = new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:DefaultConnection", pg.ConnectionString)]).Build();
        await using var services = new ServiceCollection().AddSingleton<IDbContextFactory<ApplicationDbContext>>(new Factory(pg)).BuildServiceProvider();
        await using var store = new SportRentalZiarnoStoreHolder(settings, services, TimeProvider.System, NullLoggerFactory.Instance);
        await store.EnsureCreatedAsync();
        var spend = new VoiceSpend(store, [new SportRentalPostgresUsageSinkAdapter(store)], settings, TimeProvider.System);
        using var usage = JsonDocument.Parse(Usage);
        var answer = VoiceUsage.Read(usage.RootElement);

        (await spend.AddAsync(tenant, user, answer)).Should().BeNull("po pierwszej odpowiedzi zostaje jeszcze na następną");
        (await store.GetTenantSpentAsync(tenant)).Today.Should().Be(0.04032m);

        (await spend.AddAsync(tenant, user, answer)).Should().Contain("dzienny limit kosztów AI wypożyczalni");
        (await store.GetTenantSpentAsync(tenant)).Today.Should().Be(0.08064m, "druga odpowiedź padła, więc też kosztowała");

        var now = DateTimeOffset.UtcNow;
        var row = (await store.GetTenantUsageByModelAsync(tenant, now.AddHours(-1), now.AddMinutes(5), flushFirst: true)).Should().ContainSingle().Subject;
        row.Calls.Should().Be(2);
        row.CostIn("USD").Should().Be(0.08064m);
        AiChatSettings.TaskName(row.Key).Should().Be("Rozmowa głosowa");
    }

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateDbContext();
    }
}
