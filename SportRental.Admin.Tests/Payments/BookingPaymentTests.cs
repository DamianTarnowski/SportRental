using AwesomeAssertions;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Payments;

public sealed class BookingPaymentTests
{
    [Fact]
    public void CheckoutBilling_UsesTheChoiceForThisOrderWithoutMutatingTheAccount()
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(), FullName = "Jan Testowy", CompanyName = "Domyślna firma",
            Email = "test@example.test", Nip = "5252248481"
        };

        var personal = CheckoutBuyer.ForOrder(customer, new CheckoutBilling(Company: null));
        Assert.True(personal is CheckoutCustomerSnapshot { CompanyName: null, Nip: null } buyer &&
            buyer.CustomerId == customer.Id && buyer.Email == customer.Email && buyer.FullName == customer.FullName);
        var company = CheckoutBuyer.ForOrder(customer, new CheckoutBilling(new("  Firma na wyjazd  ", "PL 526 104 08 28")));
        Assert.True(company is CheckoutCustomerSnapshot { CompanyName: "Firma na wyjazd", Nip: "5261040828" });
        Assert.True(CheckoutBuyer.ForOrder(customer, new CheckoutBilling(new("  ", "5261040828"))) is ReservationRefused);
        Assert.True(CheckoutBuyer.ForOrder(customer, new CheckoutBilling(new("Firma", "5261040829"))) is ReservationRefused);
        Assert.True(CheckoutBuyer.ForOrder(customer, new CheckoutBilling(new("Firma", ""))) is ReservationRefused);

        var legacy = CheckoutBuyer.ForOrder(customer, null);
        Assert.True(legacy is CheckoutCustomerSnapshot { CompanyName: "Domyślna firma", Nip: "5252248481" });
        customer.CompanyName.Should().Be("Domyślna firma");
        customer.Nip.Should().Be("5252248481");
    }

    [Fact]
    public void ZeroFeeAndVoucherOnlyBookings_NeverOfferACashRefund()
    {
        var free = new Rental { Status = RentalStatus.Confirmed, PaymentStatus = "DiscountCovered" };
        RefundQuote.Capture(free, 0m).CanRefund.Should().BeFalse();
        var voucher = new Rental
        {
            Status = RentalStatus.Confirmed, TotalAmount = 100m, PaidAmount = 100m, PaymentStatus = "VoucherPaid"
        };
        RefundQuote.Capture(voucher, 0m).CanRefund.Should().BeFalse();
        voucher.DepositAmount = 35m;
        voucher.DepositPaidAtUtc = DateTime.UnixEpoch;
        voucher.PaymentIntentId = "online-deposit-for-qa";
        var withDeposit = RefundQuote.Capture(voucher, 100m);
        withDeposit.CanRefund.Should().BeTrue();
        Assert.True(withDeposit.Target is RefundTarget.SecurityDeposit { Amount: 35m, Online: true });
    }
}
