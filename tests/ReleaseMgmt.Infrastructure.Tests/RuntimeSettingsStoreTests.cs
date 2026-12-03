using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.Ai.Providers;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-212: the host settings file (atomic, re-read when it changes, never silent about a bad file), the licence precedence and the connection test's wording.</summary>
public class RuntimeSettingsStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-rss-").FullName;
    private string File_ => Path.Combine(_dir, "sub", "runtime-settings.json");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Nothing_is_set_until_someone_sets_it_and_a_save_is_atomic_and_visible_at_once()
    {
        var s = new RuntimeSettingsStore(File_);
        Assert.Null(s.Current.PdfLicense);
        Assert.Null(s.Problem);
        var was = s.Update(x => { x.PdfLicense = "Community"; x.PdfLicenseConfirmedByUserId = "u1"; });
        Assert.Null(was.PdfLicense);
        Assert.Equal("Community", s.Current.PdfLicense);
        Assert.Equal(1, s.Current.Revision);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(File_)!, "*.tmp"));   // the temp file was moved over, not left behind
        Assert.Equal("Community", new RuntimeSettingsStore(File_).Current.PdfLicense);   // a second host process reads the same file
        s.Restore(was);
        Assert.Null(s.Current.PdfLicense);
        Assert.Equal(2, s.Current.Revision);
    }

    [Fact]
    public void A_file_changed_by_someone_else_is_read_again_and_a_bad_one_is_reported_not_applied()
    {
        var s = new RuntimeSettingsStore(File_);
        s.Update(x => x.PdfLicense = "Community");
        File.WriteAllText(File_, "{\"PdfLicense\":\"Enterprise\",\"Revision\":9}");
        File.SetLastWriteTimeUtc(File_, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal("Enterprise", s.Current.PdfLicense);
        File.WriteAllText(File_, "not json at all");
        File.SetLastWriteTimeUtc(File_, DateTime.UtcNow.AddMinutes(2));
        Assert.Null(s.Current.PdfLicense);
        Assert.Contains("could not be read", s.Problem);
        s.Update(x => x.PdfLicense = "Professional");   // saving writes a good file again
        Assert.Null(s.Problem);
        Assert.Equal("Professional", s.Current.PdfLicense);
    }

    private static ExportOptions Options(string? deployment, Func<string?>? runtime) =>
        new(Path.GetTempPath(), deployment, false, 5, TimeSpan.FromMinutes(5), 2, 5000, null) { RuntimeLicense = runtime };

    [Fact]
    public void The_deployment_licence_wins_over_the_one_chosen_in_the_app_and_nothing_is_defaulted()
    {
        Assert.Contains("licence is not configured", Options(null, () => null).LicenseProblem);
        Assert.Contains("Runtime settings", Options(null, null).LicenseProblem);
        Assert.Null(Options(null, () => "Professional").LicenseProblem);
        Assert.Equal("Professional", Options(null, () => "Professional").EffectiveLicense);
        var wins = Options("Enterprise", () => "Community");
        Assert.True(wins.LicenseSetByDeployment);
        Assert.Equal("Enterprise", wins.EffectiveLicense);
        Assert.Contains("not a QuestPDF licence tier", Options(null, () => "Freeware").LicenseProblem);
        Assert.Contains("not permitted", Options(null, () => "Evaluation").LicenseProblem);   // Evaluation can come only from a Development deployment's own config
    }

    private sealed class Throwing(Exception ex) : IAiProvider
    {
        public string Name => "t"; public bool RequiresKey => true;
        public Task<AiProviderResponse> CompleteAsync(AiProviderRequest request, CancellationToken ct) => throw ex;
        public Task<IReadOnlyList<AiProviderResponse?>> CompleteBatchAsync(IReadOnlyList<AiProviderRequest> requests, CancellationToken ct) => throw ex;
    }
    private sealed class Keys(bool has) : IAiKeyStore
    {
        public Task<bool> HasKeyAsync(CancellationToken ct = default) => Task.FromResult(has);
        public Task<string?> GetKeyAsync(CancellationToken ct = default) => Task.FromResult<string?>(has ? "k" : null);
        public Task SetKeyAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ClearKeyAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    [Theory]
    [InlineData(401, "Refused", "did not accept the key")]
    [InlineData(403, "Refused", "not allowed")]
    [InlineData(404, "Refused", "does not know the model")]
    [InlineData(429, "Refused", "limiting requests")]
    [InlineData(503, "Unreachable", "problem of its own")]
    [InlineData(418, "Refused", "HTTP 418")]
    public async Task The_connection_test_names_a_refusal_in_words_and_never_the_key(int status, string outcome, string words)
    {
        var t = new AiConnectionTester(new Throwing(new AiProviderException($"The provider answered {status}", false, httpStatus: status)), new Keys(true), new TestOptions());
        var r = await t.TestAsync(CancellationToken.None);
        Assert.Equal(outcome, r.Outcome);
        Assert.Contains(words, r.Message);
    }

    [Fact]
    public async Task The_connection_test_says_when_there_is_no_key_and_when_the_network_fails()
    {
        Assert.Equal("NoKey", (await new AiConnectionTester(new Throwing(new Exception("x")), new Keys(false), new TestOptions()).TestAsync(CancellationToken.None)).Outcome);
        var net = await new AiConnectionTester(new Throwing(new AiProviderException("The provider could not be reached", true)), new Keys(true), new TestOptions()).TestAsync(CancellationToken.None);
        Assert.Equal("Unreachable", net.Outcome);
        var ok = await new AiConnectionTester(new FakeAiClient(), new Keys(false), new TestOptions()).TestAsync(CancellationToken.None);
        Assert.Equal("Works", ok.Outcome);
    }

    private sealed class TestOptions : IOptionsMonitor<AiOptions>
    {
        public AiOptions CurrentValue { get; } = new();
        public AiOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AiOptions, string?> listener) => null;
    }
}
