using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Confluente;

public sealed class GatewaySettings
{
    public string Bind { get; set; } = "http://127.0.0.1:8787";
    public string Token { get; set; } = "local-only-token";
    public string DefaultModel { get; set; } = "auto";
    public string LedgerDir { get; set; } = "ledger";
    public bool DryRun { get; set; }
    public int PriceTtlDays { get; set; } = 7;
    // Auth modes:
    //   static        — bearer must equal Token (exactly the old behavior)
    //   subscription  — any OAuth bearer (sk-ant-oat01-…) is accepted and
    //                    forwarded to passthrough providers
    //   both          — accept either (default)
    public string AuthMode { get; set; } = "both";
    // Zero-cost ranking for subscription-billed models (S2): auto = on when
    // the anthropic provider has auth: passthrough; on/off force.
    public string SubscriptionMode { get; set; } = "auto";
    // Classifier requests (query_source: auto_mode) skip the subscription by
    // default — tiny frequent calls shouldn't burn quota.
    public bool ClassifierSubscription { get; set; }
    // Soft quota filter: max subscription-billed requests per model per
    // rolling 5-hour window (a depletion estimate — the real quota is shared
    // with claude.ai). 0 = never filter; 429 quarantine is the real backstop.
    public int SubscriptionQuotaLimit { get; set; }
}

public sealed class ProviderDef
{
    public string ApiBase { get; set; } = "";
    public string Wire { get; set; } = "openai";
    // auth: key | passthrough. passthrough forwards the client's OAuth bearer
    // upstream (subscription billing); the provider key (key_env/key_file)
    // remains the fallback when the client sent no OAuth token.
    public string Auth { get; set; } = "key";
    public string KeyEnv { get; set; } = "";
    public string KeyFile { get; set; } = ""; // optional: ~/.secrets/<name>.key
}

// Hours of a peak billing window in UTC (decimal hours, wrap-aware:
// start 1 / end 4 = 01:00–04:00; start 22 / end 2 = 22:00–02:00).
public sealed class PeakWindowDef
{
    public double Start { get; set; }
    public double End { get; set; }
    public string Days { get; set; } = "weekdays";
}

// Full price matrix for one model. CostIn/CostOut are the DRIVER rates
// (cache-miss input, output) at the peak rate when peak_windows_utc is set;
// the off_peak_* fields bill outside those windows. All $/MTok.
public sealed class PriceDef
{
    public double CostIn { get; set; }
    public double CostOut { get; set; }
    public double? CacheHitIn { get; set; }
    public double? OffPeakIn { get; set; }
    public double? OffPeakOut { get; set; }
    public double? OffPeakCacheHitIn { get; set; }
    public List<PeakWindowDef> PeakWindowsUtc { get; set; } = new();
    public string? PromoUntil { get; set; }
}

public sealed class ModelDef
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "";
    public int Context { get; set; } = 128000;
    public string OrSlug { get; set; } = "";
    // legacy flat seed; use Prices for the full matrix
    public double CostIn { get; set; }
    public double CostOut { get; set; }
    public PriceDef? Prices { get; set; }
    public List<string> Caps { get; set; } = new();
    public string KeyFile { get; set; } = ""; // optional: overrides provider key_file
    // How the model handles the Anthropic `thinking` parameter (verified
    // against the real endpoints, see models.yaml):
    //   flexible    (default) accepts enabled or disabled
    //   always_on   rejects thinking:disabled with a 400 — classifier
    //               requests get an enabled+fixed-budget override and a
    //               max_tokens raise so the verdict has room after thinking
    //   requires_on rejects thinking:disabled with a 400 (same classifier
    //               treatment as always_on)
    public string Thinking { get; set; } = "flexible";
    // Quality weight in the cost driver (§4.3): ranking score = cost / quality.
    // Default 1.0 = no adjustment; higher values prefer the model (its effective
    // cost shrinks). A preference knob, not price data — lives in the registry,
    // never the price store.
    public double Quality { get; set; } = 1.0;
    // Eligible for zero-cost ranking in subscription mode (S2); prices stay
    // the pay-as-you-go rates for auth: key and for the ledger otherwise.
    public bool Subscription { get; set; }
    // Registered but off: never advertised by /v1/models and never picked by
    // the auto router. An explicit /model pin (or force CLI) still reaches it.
    public bool Disabled { get; set; }
}

// Key material never lives in config files: `key_file` points at a text
// file holding the bare key. Resolution order: model key_file → provider
// key_file → provider key_env. `~` expands to $HOME; relative paths resolve
// against the config dir. Files are read per request, so rotating a key is
// just rewriting the file. A configured key_file that is missing or empty
// fails loudly (529 naming the file) — no silent fallback.
public static class Keys
{
    public static (string Key, string Source) Get(ProviderDef p, ModelDef? m, string configDir)
    {
        var file = !string.IsNullOrEmpty(m?.KeyFile) ? m.KeyFile : p.KeyFile;
        if (!string.IsNullOrEmpty(file))
        {
            var path = ResolvePath(file, configDir);
            string content;
            try { content = File.ReadAllText(path).Trim(); }
            catch (Exception) { return ("", $"key_file '{file}' unreadable"); }
            if (content.Length == 0) return ("", $"key_file '{file}' empty");
            return (content, $"key_file '{file}'");
        }
        var env = p.KeyEnv;
        if (string.IsNullOrEmpty(env)) return ("", "no key source configured");
        var v = Environment.GetEnvironmentVariable(env) ?? "";
        if (v.Length == 0) return ("", $"key_env '{env}' unset");
        return (v, $"key_env '{env}'");
    }

    public static string ResolvePath(string path, string configDir)
    {
        var sep = Path.DirectorySeparatorChar;
        if (path == "~" || path.StartsWith("~" + sep, StringComparison.Ordinal))
            path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[1..].TrimStart(sep));
        if (!Path.IsPathRooted(path)) path = Path.Combine(configDir, path);
        return Path.GetFullPath(path);
    }
}

public sealed class AppConfig
{
    public GatewaySettings Gateway { get; set; } = new();
    public Dictionary<string, ProviderDef> Providers { get; set; } = new();
    public List<ModelDef> Models { get; set; } = new();
}

public static class ConfigLoader
{
    public static AppConfig Load(string dir)
    {
        var d = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();
        var cfg = new AppConfig();
        // All three files are required — fail fast instead of silently
        // running with an empty config (wrong dir is the usual cause).
        cfg.Gateway = Read<GatewaySettings>(d, Path.Combine(dir, "gateway.yaml"));
        cfg.Providers = Read<Dictionary<string, ProviderDef>>(d, Path.Combine(dir, "providers.yaml"));
        cfg.Models = Read<List<ModelDef>>(d, Path.Combine(dir, "models.yaml"));
        return cfg;
    }

    private static T Read<T>(IDeserializer d, string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"config file not found: {path}");
        return d.Deserialize<T>(File.ReadAllText(path));
    }
}
