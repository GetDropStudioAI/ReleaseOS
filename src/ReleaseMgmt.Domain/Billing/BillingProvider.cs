namespace ReleaseMgmt.Domain.Billing;

/// <summary>
/// REOS-203: the billing provider behind an interface. ReleaseOS never talks to a payment provider except through this seam, and this build ships ONE implementation, the in-process sandbox
/// (<c>SandboxBillingProvider</c>, the fake used by every test and by the demo): no real provider is called and no real credential exists anywhere in the repository. A real adapter later
/// implements this interface; its keys go in the per-tenant secret store / Data Protection (CLAUDE.md rule 11), never in SQLite or committed configuration.
/// The provider holds the money side (customers, subscriptions, invoices, payment attempts); ReleaseOS holds the entitlement side and mirrors the provider's state by reference.
/// </summary>
public interface IBillingProvider
{
    string Key { get; }

    Task<ProviderCustomer> EnsureCustomerAsync(string tenantId, string name, CancellationToken ct = default);
    Task<ProviderSubscription> CreateSubscriptionAsync(ProviderSubscriptionRequest request, CancellationToken ct = default);
    Task<ProviderSubscription> UpdateSubscriptionAsync(string subscriptionRef, ProviderSubscriptionRequest request, CancellationToken ct = default);
    Task CancelSubscriptionAsync(string subscriptionRef, CancellationToken ct = default);
    /// <summary>A one-off charge (an AI credit pack). The returned invoice is Paid, Open (awaiting payment) or Failed; a later event settles an Open one.</summary>
    Task<ProviderInvoice> CreateInvoiceAsync(ProviderInvoiceRequest request, CancellationToken ct = default);
    /// <summary>Everything the provider has invoiced on a subscription, for reconciliation after a missed event.</summary>
    Task<IReadOnlyList<ProviderInvoice>> ListInvoicesAsync(string subscriptionRef, CancellationToken ct = default);
    Task<ProviderSubscription?> GetSubscriptionAsync(string subscriptionRef, CancellationToken ct = default);
    /// <summary>Checks the signature of an incoming event and reads it. Null when the signature is wrong or the body is not an event (the caller answers 401 and records nothing).</summary>
    BillingEventEnvelope? Verify(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body);
}

public sealed record ProviderCustomer(string Ref);

public sealed record ProviderSubscriptionRequest(string CustomerRef, string PlanKey, string Interval, int ExtraBuilderSeats, IReadOnlyCollection<string> AddOns, DateTime? TrialEndsAt, long AmountCents, string Currency);

/// <summary>The provider's view of a subscription. <c>Status</c> is the provider's: trialing, active, past_due, canceled.</summary>
public sealed record ProviderSubscription(string Ref, string CustomerRef, string Status, DateTime? CurrentPeriodStart, DateTime? CurrentPeriodEnd, ProviderInvoice? FirstInvoice);

public sealed record ProviderInvoiceRequest(string SubscriptionRef, string Kind, string? ItemKey, string Description, long AmountCents, string Currency);

public sealed record ProviderInvoice(string Ref, string SubscriptionRef, string Kind, string? ItemKey, string Description, long AmountCents, string Currency, string Status, DateTime IssuedAt, DateTime? PaidAt);

/// <summary>An event the provider sent, verified. <c>Id</c> is the provider's own id, which is what makes a repeat a no-op. The raw body is hashed, never kept (it can carry card and contact details).</summary>
public sealed record BillingEventEnvelope(string Id, string Type, string? SubscriptionRef, string? InvoiceRef, DateTime OccurredAt, string BodySha256);

public static class BillingEventTypes
{
    public const string InvoicePaid = "invoice.paid", InvoicePaymentFailed = "invoice.payment_failed", SubscriptionCanceled = "subscription.canceled", SubscriptionRenewed = "subscription.renewed";
}

public static class ProviderInvoiceStatuses
{
    public const string Open = "Open", Paid = "Paid", Failed = "Failed", Void = "Void";
}
