using FluentAssertions;

namespace SportRental.Admin.Tests.Components;

public sealed class RentalsAvailabilitySourceTests
{
    [Fact]
    public void Save_GroupsDuplicateProductRowsBeforeCheckingRequestedQuantity()
    {
        var source = LoadRentalsSource();

        source.Should().Contain("editModel.StartDateUtc");
        source.Should().Contain("CounterRentalSnapshot.Capture(editModel, editItems)");
        source.Should().Contain("CounterRentalWriter.SaveAsync(DbFactory, tenantId, draft, _originalRental)");
        var writer = LoadAdminSource("Services", "Rentals", "CounterRentalWriter.cs");
        writer.Should().Contain("draft.Lines.GroupBy(item => item.ProductId)");
        writer.Should().Contain("Quantity = group.Sum(item => (long)item.Quantity)");
        writer.Should().Contain("foreach (var item in requested)");
        writer.Should().Contain("item.Quantity > free");
        writer.Should().Contain("Quantity = item.Quantity,");
        writer.Should().Contain("header.StartDateUtc, header.EndDateUtc");
    }

    [Fact]
    public void EditAvailability_ExcludesCurrentRentalFromReservedMap()
    {
        var source = LoadRentalsSource();

        source.Should().Contain("var excludedRental = editModel.Id == Guid.Empty ? (Guid?)null : editModel.Id;");
        source.Should().Contain("InventoryAvailability.ForTenantAsync(");
        source.Should().Contain("excludeRentalId: excludedRental");
        source.Should().Contain("period.StartUtc, period.EndUtc");
        var inventory = LoadAdminSource("Services", "Guards", "InventoryAvailability.cs");
        inventory.Should().Contain("if (excludeRentalId.HasValue)");
        inventory.Should().Contain("blockingRentals = blockingRentals.Where(rental => rental.Id != excludeRentalId.Value);");
        inventory.Should().Contain(".Join(blockingRentals");
        inventory.Should().Contain("h.ExpiresAtUtc > nowUtc");
    }

    [Fact]
    public void QuickSkuAndScanner_DoNotAddMoreThanCurrentlyAvailable()
    {
        var source = LoadRentalsSource();

        source.Split("var available = GetAvail(product.Id);").Should().HaveCountGreaterThanOrEqualTo(3);
        source.Should().Contain("qty = available;");
        source.Should().Contain("nie ma wolnych sztuk w wybranym terminie");
    }

    private static string LoadRentalsSource() =>
        LoadAdminSource("Components", "Pages", "Admin", "Rentals.razor");

    private static string LoadAdminSource(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "SportRental.Admin", Path.Combine(parts));

            if (File.Exists(candidate))
                return File.ReadAllText(candidate);

            directory = directory.Parent;
        }

        throw new FileNotFoundException("Nie znaleziono źródeł panelu.", Path.Combine(parts));
    }
}
