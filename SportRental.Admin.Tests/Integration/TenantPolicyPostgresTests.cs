using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Components.Pages.Admin;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class TenantPolicyPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();

    [Fact]
    public async Task SimultaneousPolicyEditsPreserveOneVersionAndUndoCannotOverrideALaterChange()
    {
        await SeedAsync();
        var service = Settings();
        var saved = await service.GetTenantAiGovernanceAsync(_shop);
        var left = new TenantPolicyEdit.SetLimits(AiWriteMode.AutoExecute, 0.0150m, 4m);
        var right = new TenantPolicyEdit.SetLimits(AiWriteMode.Suggest, 0.0250m, 6m);
        var outcomes = await Task.WhenAll(
            service.SavePolicyAsync(_shop, left, _actor, "Właściciel", saved),
            service.SavePolicyAsync(_shop, right, _actor, "Właściciel", saved));
        outcomes.Count(result => result is TenantAiGovernanceDto).Should().Be(1);
        outcomes.Count(result => result is PolicyConflict).Should().Be(1);
        var current = await service.GetTenantAiGovernanceAsync(_shop);
        foreach (var result in outcomes)
        {
            if (result is PolicyConflict conflict)
                conflict.Current.Should().Be(current);
            if (result is TenantAiGovernanceDto applied)
                applied.Should().Be(current);
        }
        var undo = new TenantPolicyEdit.Restore(TenantAiPreferences.From(saved));
        Assert.True(await service.SavePolicyAsync(_other, undo, _actor, null, current) is PolicyInvalid);
        var changed = new TenantPolicyEdit.SetLimits(null, 0m, 8m);
        Assert.True(await service.SavePolicyAsync(_shop, changed, _actor, null, current) is TenantAiGovernanceDto);
        Assert.True(await service.SavePolicyAsync(_shop, undo, _actor, null, current) is PolicyConflict);

        var final = await service.GetTenantAiGovernanceAsync(_shop);
        final.AiWriteMode.Should().Be(current.AiWriteMode);
        final.EffectiveDailyBudgetUsd.Should().Be(0m);
        final.EffectiveMonthlyBudgetUsd.Should().Be(8m);
        (await service.GetTenantAiGovernanceAsync(_other)).DailyBudgetUsd.Should().BeNull();
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        (await db.AuditLogs.CountAsync(a => a.Action == "AiGovernance.Updated")).Should().Be(2);
        (await db.AuditLogs.CountAsync(a => a.Action == "AiGovernance.Restored")).Should().Be(0);
    }

    [Fact]
    public async Task UnlimitedPlatformBudgetIsDistinctFromZeroAndUndoRestoresInheritedLimits()
    {
        await SeedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ziarno:Budget:TenantDailyUsd"] = "unlimited",
            ["Ziarno:Budget:TenantMonthlyUsd"] = "25.175"
        }).Build();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var limits = new SportRentalZiarnoStoreHolder(config, provider, TimeProvider.System, NullLoggerFactory.Instance);
        var service = Settings(limits);
        var original = await service.GetTenantAiGovernanceAsync(_shop);
        original.EffectiveDailyBudgetUsd.Should().BeNull();
        original.EffectiveMonthlyBudgetUsd.Should().Be(25.175m);
        var next = new TenantPolicyEdit.SetLimits(AiWriteMode.AutoExecute, 0m, 12m);
        var result = await service.SavePolicyAsync(_shop, next, _actor, null, original);
        Assert.True(result is TenantAiGovernanceDto { AiWriteMode: AiWriteMode.AutoExecute, EffectiveDailyBudgetUsd: 0m });
        var current = await service.GetTenantAiGovernanceAsync(_shop);
        Assert.True(await service.SavePolicyAsync(_shop, new TenantPolicyEdit.Restore(TenantAiPreferences.From(original)),
            _actor, null, current) is TenantAiGovernanceDto);
        (await service.GetTenantAiGovernanceAsync(_shop)).Should().Be(original);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var events = await db.AuditLogs.Where(a => a.EntityId == _shop).ToListAsync();
        events.Should().HaveCount(2).And.OnlyContain(ev => ev.UserGuid == _actor);
        events.Select(ev => ev.Action).Should().BeEquivalentTo(new[] { "AiGovernance.Updated", "AiGovernance.Restored" });
    }

    [Fact]
    public async Task InvalidPolicyDoesNotChangeTheModeOrLeaveAPartialAuditEntry()
    {
        await SeedAsync();
        var service = Settings();
        var original = await service.GetTenantAiGovernanceAsync(_shop);
        TenantPolicyEdit[] invalid =
        [
            new TenantPolicyEdit.SetMode((AiWriteMode)77),
            new TenantPolicyEdit.SetLimits(AiWriteMode.AutoExecute, 10m, 9.99m),
            new TenantPolicyEdit.SetLimits(AiWriteMode.AutoExecute, -0.01m, 25m),
            new TenantPolicyEdit.SetLimits(AiWriteMode.AutoExecute, 0.00005m, 25m),
            new TenantPolicyEdit.SetLimits(null, null, 25.00001m),
            new TenantPolicyEdit.SetLimits(null, null, 100000.01m)
        ];
        foreach (var proposal in invalid)
            Assert.True(await service.SavePolicyAsync(_shop, proposal, _actor, null) is PolicyInvalid);
        (await service.GetTenantAiGovernanceAsync(_shop)).Should().Be(original);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        (await db.AuditLogs.CountAsync()).Should().Be(0);

        Assert.True(AiChatSettings.TryLimit(" 0,0150 ", out var amount));
        amount.Should().Be(0.015m);
        Assert.True(AiChatSettings.TryLimit("13.7025", out var precise));
        precise.Should().Be(13.7025m);
        Assert.True(AiChatSettings.TryLimit(" ", out var inherited));
        inherited.Should().BeNull();
        foreach (var value in new[] { "6,00001", "5.5.0", "1.200,50", "abc", "-1", "1e2" })
            Assert.False(AiChatSettings.TryLimit(value, out _));
    }

    private ChatSettingsService Settings(SportRentalZiarnoStoreHolder? limits = null) =>
        new(new Factory(pg), NullLogger<ChatSettingsService>.Instance, limits);

    private async Task SeedAsync()
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.AddRange(new Tenant { Id = _shop, Name = "Punkt A" }, new Tenant { Id = _other, Name = "Punkt B" });
        await db.SaveChangesAsync();
    }

    private sealed class Factory(PostgresFixture fixture) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => fixture.CreateUnscopedDbContext();
    }
}
