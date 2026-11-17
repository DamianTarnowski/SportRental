using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stripe;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;

namespace SportRental.Admin.Payments;

public sealed class StripePaymentGateway : IPaymentGateway
{
    private readonly StripeOptions _options;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly object _sync = new();
    private PaymentIntentService? _paymentIntentService;
    private RefundService? _refundService;

    public StripePaymentGateway(
        IOptions<StripeOptions> options,
        IServiceScopeFactory? scopeFactory = null)
    {
        _options = options.Value;
        _scopeFactory = scopeFactory;
        if (!string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            InitializeServices(_options.SecretKey);
        }
    }

    private (PaymentIntentService PaymentIntents, RefundService Refunds) GetServices()
    {
        if (_paymentIntentService is not null && _refundService is not null)
        {
            return (_paymentIntentService, _refundService);
        }

        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            throw new InvalidOperationException("Stripe:SecretKey is required in configuration");
        }

        lock (_sync)
        {
            if (_paymentIntentService is null || _refundService is null)
            {
                InitializeServices(_options.SecretKey);
            }

            return (_paymentIntentService!, _refundService!);
        }
    }

    private void InitializeServices(string secretKey)
    {
        var client = new StripeClient(secretKey);
        _paymentIntentService = new PaymentIntentService(client);
        _refundService = new RefundService(client);
    }

    public async Task<PaymentIntentDto> CreatePaymentIntentAsync(
        Guid tenantId,
        decimal amount,
        decimal depositAmount,
        string currency,
        Dictionary<string, string>? metadata = null)
    {
        var (paymentIntents, _) = GetServices();

        // Stripe uses smallest currency unit (grosze for PLN, cents for USD)
        var amountInCents = (long)(amount * 100);
        var depositInCents = (long)(depositAmount * 100);

        var createOptions = new PaymentIntentCreateOptions
        {
            Amount = amountInCents,
            Currency = currency.ToLowerInvariant(),
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
            {
                Enabled = true,
                AllowRedirects = "never" // For rental equipment, we want immediate payments only
            },
            CaptureMethod = "automatic", // Auto-capture for deposits
            Metadata = new Dictionary<string, string>
            {
                ["tenant_id"] = tenantId.ToString(),
                ["deposit_amount"] = depositInCents.ToString(),
                ["total_amount"] = amountInCents.ToString(),
                ["source"] = "sport_rental_admin"
            }
        };

        // Add custom metadata if provided
        if (metadata != null)
        {
            foreach (var (key, value) in metadata)
            {
                createOptions.Metadata[key] = value;
            }
        }

        if (_scopeFactory is not null && tenantId != Guid.Empty)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetService<IDbContextFactory<ApplicationDbContext>>();
            if (dbFactory is not null)
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                var tenantRouting = await db.Tenants
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Where(t => t.Id == tenantId)
                    .Select(t => new TenantStripeConnectRouting(
                        t.Id,
                        t.IsDemo,
                        t.StripeConnectedAccountId,
                        t.PlatformFeePercent))
                    .FirstOrDefaultAsync();
                StripeCheckoutOptionsBuilder.ApplyConnectRoutingToPaymentIntent(createOptions, amountInCents, tenantRouting);
            }
        }

        var paymentIntent = await paymentIntents.CreateAsync(createOptions);

        return MapToDto(paymentIntent, depositAmount);
    }

    public async Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id)
    {
        var (paymentIntents, _) = GetServices();
        try
        {
            var paymentIntent = await paymentIntents.GetAsync(id);

            if (!VerifyTenantOwnership(paymentIntent, tenantId))
            {
                return null;
            }

            var depositAmount = paymentIntent.Metadata.TryGetValue("deposit_amount", out var deposit)
                ? decimal.Parse(deposit) / 100m
                : 0m;

            return MapToDto(paymentIntent, depositAmount);
        }
        catch (StripeException)
        {
            return null;
        }
    }

    public async Task<bool> CapturePaymentAsync(Guid tenantId, string id)
    {
        var (paymentIntents, _) = GetServices();
        try
        {
            var paymentIntent = await paymentIntents.GetAsync(id);

            // Verify tenant
            if (!VerifyTenantOwnership(paymentIntent, tenantId))
            {
                return false;
            }

            if (paymentIntent.Status == "requires_capture")
            {
                var captureOptions = new PaymentIntentCaptureOptions();
                await paymentIntents.CaptureAsync(id, captureOptions);
            }

            return true;
        }
        catch (StripeException)
        {
            return false;
        }
    }

    public async Task<bool> CancelPaymentAsync(Guid tenantId, string id)
    {
        var (paymentIntents, _) = GetServices();
        try
        {
            var paymentIntent = await paymentIntents.GetAsync(id);

            // Verify tenant
            if (!VerifyTenantOwnership(paymentIntent, tenantId))
            {
                return false;
            }

            if (paymentIntent.Status is "requires_payment_method" or "requires_confirmation" or "requires_action" or "requires_capture")
            {
                var cancelOptions = new PaymentIntentCancelOptions
                {
                    CancellationReason = "requested_by_customer"
                };
                await paymentIntents.CancelAsync(id, cancelOptions);
                return true;
            }

            return false; // Already succeeded or canceled
        }
        catch (StripeException)
        {
            return false;
        }
    }

    public async Task<bool> RefundPaymentAsync(
        Guid tenantId,
        string id,
        decimal? amount = null,
        string? reason = null,
        string? idempotencyKey = null)
    {
        var (paymentIntents, refunds) = GetServices();
        try
        {
            var paymentIntent = await paymentIntents.GetAsync(id);

            // Verify tenant
            if (!VerifyTenantOwnership(paymentIntent, tenantId))
            {
                return false;
            }

            if (paymentIntent.Status != "succeeded")
            {
                return false; // Can only refund succeeded payments
            }

            var refundOptions = new RefundCreateOptions
            {
                PaymentIntent = id,
                Reason = reason switch
                {
                    "duplicate" => "duplicate",
                    "fraudulent" => "fraudulent",
                    _ => "requested_by_customer"
                }
            };

            if (amount.HasValue)
            {
                refundOptions.Amount = (long)(amount.Value * 100);
            }

            var requestOptions = string.IsNullOrWhiteSpace(idempotencyKey)
                ? null
                : new RequestOptions { IdempotencyKey = idempotencyKey };
            await refunds.CreateAsync(refundOptions, requestOptions);
            return true;
        }
        catch (StripeException)
        {
            return false;
        }
    }

    private static PaymentIntentDto MapToDto(PaymentIntent paymentIntent, decimal depositAmount)
    {
        var status = paymentIntent.Status switch
        {
            "succeeded" => PaymentIntentStatus.Succeeded,
            "canceled" => PaymentIntentStatus.Canceled,
            "processing" => PaymentIntentStatus.Processing,
            "requires_payment_method" => PaymentIntentStatus.RequiresPaymentMethod,
            "requires_confirmation" => PaymentIntentStatus.RequiresConfirmation,
            "requires_action" => PaymentIntentStatus.RequiresAction,
            "requires_capture" => PaymentIntentStatus.RequiresCapture,
            _ => PaymentIntentStatus.Pending
        };

        return new PaymentIntentDto
        {
            Id = paymentIntent.Id,
            Amount = paymentIntent.Amount / 100m,
            DepositAmount = depositAmount,
            Currency = paymentIntent.Currency.ToUpperInvariant(),
            Status = status,
            CreatedAtUtc = paymentIntent.Created,
            ExpiresAtUtc = paymentIntent.Created.AddHours(24), // Stripe payment intents expire after 24h
            ClientSecret = paymentIntent.ClientSecret // Needed for frontend Stripe.js
        };
    }

    private static bool VerifyTenantOwnership(PaymentIntent paymentIntent, Guid tenantId)
        => VerifyTenantOwnership(paymentIntent.Metadata, tenantId);

    internal static bool VerifyTenantOwnership(IReadOnlyDictionary<string, string>? metadata, Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            return true;
        }

        if (metadata is null || metadata.Count == 0)
        {
            return false;
        }

        if (metadata.TryGetValue("tenant_id", out var storedTenantId)
            && Guid.TryParse(storedTenantId, out var parsedTenantId)
            && parsedTenantId != Guid.Empty
            && parsedTenantId == tenantId)
        {
            return true;
        }

        if (metadata.TryGetValue("tenant_ids", out var tenantIdsCsv)
            && !string.IsNullOrWhiteSpace(tenantIdsCsv))
        {
            foreach (var rawSegment in tenantIdsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Guid.TryParse(rawSegment, out var candidateTenantId)
                    && candidateTenantId != Guid.Empty
                    && candidateTenantId == tenantId)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
