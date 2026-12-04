using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.GitHub;

/// <summary>
/// The <c>GitHub:*</c> configuration (REOS-170). <c>ApiBaseUrl</c> is https://api.github.com unless a GitHub Enterprise Server is used (https://ghe.example.com/api/v3/); its host must be on <c>GitHub:AllowedHosts</c>
/// (default api.github.com, port 443) and passes the same address policy as every connector. <c>MaxRetries</c> is the number of waits on a rate limit before the call fails (3), each at most <c>MaxWaitSeconds</c> (900);
/// <c>MaxPages</c> bounds one listing (50 pages of 100) and <c>MaxCommits</c> one comparison (5,000), so a runaway repository cannot hold the host.
/// </summary>
public sealed record GitHubOptions(Uri ApiBase, string[] AllowedHosts, int MaxRetries, TimeSpan MaxWait, int MaxPages, int MaxCommits, TimeSpan Timeout, string PublicBaseUrl)
{
    public const string DefaultApi = "https://api.github.com/";

    public static GitHubOptions From(IConfiguration c)
    {
        static double D(IConfiguration c, string key, double def, double min, double max) =>
            Math.Clamp(double.TryParse(c[key], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def, min, max);
        var url = (c["GitHub:ApiBaseUrl"] ?? DefaultApi).Trim();
        if (!url.EndsWith('/')) url += "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var api)) throw new InvalidOperationException("GitHub:ApiBaseUrl is not an absolute URL");
        var hosts = (c["GitHub:AllowedHosts"] ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0) hosts = ["api.github.com"];
        return new(api, hosts, (int)D(c, "GitHub:MaxRetries", 3, 0, 10), TimeSpan.FromSeconds(D(c, "GitHub:MaxWaitSeconds", 900, 0, 3_600)), (int)D(c, "GitHub:MaxPages", 50, 1, 500), (int)D(c, "GitHub:MaxCommits", 5_000, 100, 50_000),
            TimeSpan.FromSeconds(D(c, "GitHub:TimeoutSeconds", 20, 0.05, 120)), c["GitHub:PublicBaseUrl"] ?? "");
    }
}
