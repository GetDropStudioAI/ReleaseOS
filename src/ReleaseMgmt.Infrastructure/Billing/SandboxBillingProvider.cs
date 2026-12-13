using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReleaseMgmt.Domain.Billing;

namespace ReleaseMgmt.Infrastructure.Billing;

/// <summary>The sandbox declined a payment (the way a real provider declines a card): a refusal the person is told about, not a fault.</summary>
public sealed class ProviderPaymentDeclinedException(string message) : Exception(message);

/// <summary>The provider could not be reached or refused the call for another reason: surfaced as a 422 <c>BillingProviderError</c>, never swallowed (CLAUDE.md rule 8).</summary>
public sealed class BillingProviderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The fake billing provider (REOS-203): everything a provider does, held in memory and driven by the injected clock. It is the ONLY implementation in this build, used by every test and by a demo host (<c>Billing:Provider</c> =
/// <c>sandbox</c>). It makes no network call and holds no secret: events are signed with a random per-instance key that never leaves the process, which is what lets the webhook's signature check be tested for real.
/// Test controls: <see cref="DeclineNextPayment"/>, <see cref="FailInvoice"/>, <see cref="PayInvoice"/>, <see cref="TakeEvents"/> and <see cref="DropEvents"/> (a missed webhook, which reconciliation repairs).
/// </summary>
public sealed class SandboxBillingProvider(TimeProvider time) : IBillingProvider
{
    public const string SignatureHeader = "X-Sandbox-Signature";
    public string Key => "sandbox";

    private readonly object _gate = new();
    private readonly byte[] _signingKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, string> _customers = [];                  // ref -> tenant id
    private readonly Dictionary<string, SandboxSub> _subs = [];
    private readonly List<ProviderInvoice> _invoices = [];
    private readonly List<(IReadOnlyDictionary<string, string> Headers, byte[] Body)> _events = [];
    private int _seq, _declineNext, _openNext;
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private sealed class SandboxSub
    {
        public string Ref = "", CustomerRef = "", Plan = "", Interval = "", Status = "";
        public DateTime? Start, End;
    }

    // ---- test controls ----------------------------------------------------------------------------------------------------------------

    /// <summary>The next <paramref name="count"/> payments (subscription charge, one-off invoice) are declined.</summary>
    public void DeclineNextPayment(int count = 1) { lock (_gate) _declineNext = count; }

    /// <summary>The next <paramref name="count"/> charges are issued but not yet paid (a bank transfer, a 3-D Secure step): the invoice is Open and no event is queued until <see cref="PayInvoice"/> or <see cref="FailInvoice"/>.</summary>
    public void LeaveNextInvoiceOpen(int count = 1) { lock (_gate) _openNext = count; }

    /// <summary>The provider bills the next period of a subscription: an Open invoice, no event yet (then <see cref="FailInvoice"/> or <see cref="PayInvoice"/>).</summary>
    public ProviderInvoice CreateRenewalInvoice(string subscriptionRef, long amountCents, string currency = "USD")
    {
        lock (_gate)
        {
            var s = Get(subscriptionRef);
            var inv = new ProviderInvoice($"in_sbx_{++_seq:D4}", subscriptionRef, "Plan", s.Plan, $"{s.Plan} plan, renewal", amountCents, currency, ProviderInvoiceStatuses.Open, Now, null);
            _invoices.Add(inv);
            return inv;
        }
    }

    /// <summary>The events the provider has queued for the webhook, oldest first; taking them empties the queue (a test posts each to the service).</summary>
    public IReadOnlyList<(IReadOnlyDictionary<string, string> Headers, byte[] Body)> TakeEvents() { lock (_gate) { var e = _events.ToList(); _events.Clear(); return e; } }

    /// <summary>A webhook that never arrived: the queued events are discarded. State on the provider's side is unchanged.</summary>
    public void DropEvents() { lock (_gate) _events.Clear(); }

    /// <summary>A payment attempt on an open invoice fails now (the provider queues <c>invoice.payment_failed</c>).</summary>
    public void FailInvoice(string invoiceRef)
    {
        lock (_gate)
        {
            var i = _invoices.FindIndex(x => x.Ref == invoiceRef);
            if (i < 0) throw new BillingProviderException($"No such invoice {invoiceRef}");
            _invoices[i] = _invoices[i] with { Status = ProviderInvoiceStatuses.Failed };
            if (_subs.TryGetValue(_invoices[i].SubscriptionRef, out var s)) s.Status = "past_due";
            Queue(BillingEventTypes.InvoicePaymentFailed, _invoices[i].SubscriptionRef, invoiceRef);
        }
    }

    /// <summary>The customer pays a failed or open invoice now (the provider queues <c>invoice.paid</c>).</summary>
    public void PayInvoice(string invoiceRef)
    {
        lock (_gate)
        {
            var i = _invoices.FindIndex(x => x.Ref == invoiceRef);
            if (i < 0) throw new BillingProviderException($"No such invoice {invoiceRef}");
            _invoices[i] = _invoices[i] with { Status = ProviderInvoiceStatuses.Paid, PaidAt = Now };
            if (_subs.TryGetValue(_invoices[i].SubscriptionRef, out var s) && s.Status == "past_due") s.Status = "active";
            Queue(BillingEventTypes.InvoicePaid, _invoices[i].SubscriptionRef, invoiceRef);
        }
    }

    /// <summary>The provider ends a subscription on its own side (dunning gave up): queues <c>subscription.canceled</c>.</summary>
    public void CancelFromProvider(string subscriptionRef)
    {
        lock (_gate) { if (_subs.TryGetValue(subscriptionRef, out var s)) { s.Status = "canceled"; Queue(BillingEventTypes.SubscriptionCanceled, subscriptionRef, null); } }
    }

    /// <summary>An event signed with this provider's key for a body the test chooses (a forged-event test signs with another key instead).</summary>
    public (IReadOnlyDictionary<string, string> Headers, byte[] Body) Sign(string id, string type, string? subscriptionRef, string? invoiceRef, DateTime? at = null, byte[]? key = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { id, type, subscription = subscriptionRef, invoice = invoiceRef, occurredAt = (at ?? Now).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") });
        var sig = Convert.ToHexStringLower(HMACSHA256.HashData(key ?? _signingKey, body));
        return (new Dictionary<string, string> { [SignatureHeader] = sig }, body);
    }

    // ---- IBillingProvider -------------------------------------------------------------------------------------------------------------

    public Task<ProviderCustomer> EnsureCustomerAsync(string tenantId, string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var existing = _customers.FirstOrDefault(c => c.Value == tenantId).Key;
            if (existing is not null) return Task.FromResult(new ProviderCustomer(existing));
            var r = $"cus_sbx_{++_seq:D4}";
            _customers[r] = tenantId;
            return Task.FromResult(new ProviderCustomer(r));
        }
    }

    public Task<ProviderSubscription> CreateSubscriptionAsync(ProviderSubscriptionRequest request, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_customers.ContainsKey(request.CustomerRef)) throw new BillingProviderException($"No such customer {request.CustomerRef}");
            var s = new SandboxSub { Ref = $"sub_sbx_{++_seq:D4}", CustomerRef = request.CustomerRef, Plan = request.PlanKey, Interval = request.Interval };
            ProviderInvoice? first = null;
            if (request.TrialEndsAt is { } te) { s.Status = "trialing"; s.Start = Now; s.End = te; }
            else
            {
                first = Charge(s.Ref, "Plan", request.PlanKey, $"{request.PlanKey} plan, {request.Interval.ToLowerInvariant()}", request.AmountCents, request.Currency);   // throws when declined
                s.Status = "active"; s.Start = Now; s.End = Period(Now, request.Interval);
            }
            _subs[s.Ref] = s;
            return Task.FromResult(View(s, first));
        }
    }

    public Task<ProviderSubscription> UpdateSubscriptionAsync(string subscriptionRef, ProviderSubscriptionRequest request, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var s = Get(subscriptionRef);
            ProviderInvoice? inv = null;
            if (request.AmountCents > 0) inv = Charge(s.Ref, "Plan", request.PlanKey, $"{request.PlanKey} plan, {request.Interval.ToLowerInvariant()}", request.AmountCents, request.Currency);
            var converted = s.Status == "trialing" && request.TrialEndsAt is null;
            s.Plan = request.PlanKey; s.Interval = request.Interval;
            if (converted || s.Status == "past_due") { s.Status = "active"; s.Start = Now; s.End = Period(Now, request.Interval); }
            return Task.FromResult(View(s, inv));
        }
    }

    public Task CancelSubscriptionAsync(string subscriptionRef, CancellationToken ct = default)
    {
        lock (_gate) { Get(subscriptionRef).Status = "canceled"; return Task.CompletedTask; }
    }

    public Task<ProviderInvoice> CreateInvoiceAsync(ProviderInvoiceRequest request, CancellationToken ct = default)
    {
        lock (_gate)
        {
            Get(request.SubscriptionRef);
            return Task.FromResult(Charge(request.SubscriptionRef, request.Kind, request.ItemKey, request.Description, request.AmountCents, request.Currency));
        }
    }

    public Task<IReadOnlyList<ProviderInvoice>> ListInvoicesAsync(string subscriptionRef, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ProviderInvoice>>([.. _invoices.Where(i => i.SubscriptionRef == subscriptionRef)]);
    }

    public Task<ProviderSubscription?> GetSubscriptionAsync(string subscriptionRef, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_subs.TryGetValue(subscriptionRef, out var s) ? View(s, null) : null);
    }

    public BillingEventEnvelope? Verify(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body)
    {
        var sigHeader = headers.FirstOrDefault(h => string.Equals(h.Key, SignatureHeader, StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrEmpty(sigHeader)) return null;
        var expected = HMACSHA256.HashData(_signingKey, body.Span);
        byte[] given;
        try { given = Convert.FromHexString(sigHeader); } catch (FormatException) { return null; }
        if (!CryptographicOperations.FixedTimeEquals(expected, given)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var id = Str("id"); var type = Str("type");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(type) || !DateTime.TryParse(Str("occurredAt"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)) return null;
            return new BillingEventEnvelope(id, type, Str("subscription"), Str("invoice"), at, Convert.ToHexStringLower(SHA256.HashData(body.Span)));
        }
        catch (JsonException) { return null; }
    }

    // ---- internals --------------------------------------------------------------------------------------------------------------------

    private SandboxSub Get(string r) => _subs.TryGetValue(r, out var s) ? s : throw new BillingProviderException($"No such subscription {r}");

    private static DateTime Period(DateTime from, string interval) => interval == BillingIntervals.Monthly ? from.AddMonths(1) : from.AddYears(1);

    private static ProviderSubscription View(SandboxSub s, ProviderInvoice? first) => new(s.Ref, s.CustomerRef, s.Status, s.Start, s.End, first);

    private ProviderInvoice Charge(string subRef, string kind, string? item, string description, long cents, string currency)
    {
        if (_declineNext > 0) { _declineNext--; throw new ProviderPaymentDeclinedException("The card was declined (sandbox)"); }
        if (_openNext > 0)
        {
            _openNext--;
            var open = new ProviderInvoice($"in_sbx_{++_seq:D4}", subRef, kind, item, description, cents, currency, ProviderInvoiceStatuses.Open, Now, null);
            _invoices.Add(open);
            return open;
        }
        var inv = new ProviderInvoice($"in_sbx_{++_seq:D4}", subRef, kind, item, description, cents, currency, ProviderInvoiceStatuses.Paid, Now, Now);
        _invoices.Add(inv);
        Queue(BillingEventTypes.InvoicePaid, subRef, inv.Ref);
        return inv;
    }

    private void Queue(string type, string subRef, string? invoiceRef) =>
        _events.Add(Sign($"evt_sbx_{++_seq:D4}", type, subRef, invoiceRef));
}
