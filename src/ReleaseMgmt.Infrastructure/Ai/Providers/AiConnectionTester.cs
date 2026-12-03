using Microsoft.Extensions.Options;
using ReleaseMgmt.Domain.Ai;

namespace ReleaseMgmt.Infrastructure.Ai.Providers;

/// <summary>What "Test connection" says. <c>Outcome</c> is Works, Refused, NoKey or Unreachable; <c>Message</c> is plain words and never carries the key, a prefix of it, or the provider's response body.</summary>
public sealed record AiConnectionResult(string Outcome, string Message);

/// <summary>
/// REOS-212: one tiny fixed request (no workspace data, no user text, 8 output tokens at most) to see whether the saved key is accepted. It sits in the Providers folder because it talks to the adapter directly: it is an
/// administrator's check of the credential, not an AI feature, so it is not behind the module switch, the allowance or the AI controls (it must still work to fix a refused key). Not recorded in the AI action log.
/// </summary>
public sealed class AiConnectionTester(IAiProvider provider, IAiKeyStore keys, IOptionsMonitor<AiOptions> options)
{
    public async Task<AiConnectionResult> TestAsync(CancellationToken ct)
    {
        if (provider.RequiresKey && !await keys.HasKeyAsync(ct)) return new("NoKey", "No key is saved, so there is nothing to test. Save a key first.");
        var o = options.CurrentValue;
        var model = string.IsNullOrWhiteSpace(o.Models.Small) ? "claude-haiku-5-5" : o.Models.Small.Trim();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(o.Timeout);
        try
        {
            await provider.CompleteAsync(new AiProviderRequest(model, "connection-test", "Reply with the single word OK.", "Connection test.", 8, false), cts.Token);
            return new("Works", provider.RequiresKey ? $"The provider accepted the key (model {model})." : "The built-in test provider answered. It needs no key and makes no network call.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("Unreachable", $"The provider did not answer within {(int)o.Timeout.TotalSeconds} seconds. Check the host's network access to the provider, then try again.");
        }
        catch (AiProviderException ex)
        {
            return ex.HttpStatus switch
            {
                401 => new("Refused", "Refused: the provider did not accept the key (HTTP 401). Check it was copied whole and is still active, then save it again."),
                403 => new("Refused", "Refused: the key is not allowed to use this service or model (HTTP 403)."),
                404 => new("Refused", $"Refused: the provider does not know the model '{model}' (HTTP 404). The model name is set in configuration (Ai:Models:Small)."),
                429 => new("Refused", "Refused: the provider is limiting requests for this key (HTTP 429). Try again in a minute."),
                int s and >= 500 => new("Unreachable", $"The provider had a problem of its own (HTTP {s}). Try again later."),
                int s => new("Refused", $"Refused: the provider answered HTTP {s}."),
                null when ex.Transient => new("Unreachable", "The provider could not be reached. Check the host's network access to the provider, then try again."),
                null => new("Refused", "Refused: " + ex.Message),   // adapter messages never carry the key (AnthropicAiClient)
            };
        }
    }
}
