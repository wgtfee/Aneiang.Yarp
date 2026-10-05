using System.Reflection;
using System.Text.Json;

namespace Aneiang.Yarp.Dashboard.Infrastructure.I18n;

/// <summary>
/// Client-side internationalization dictionary for the Dashboard UI.
/// Provides zh-CN and en-US translations loaded from embedded JSON resource files.
/// Translation files are organized by business domain under Infrastructure/I18n/{locale}/.
/// </summary>
public static class DashboardI18n
{
    private const string ResourcePrefix = "Aneiang.Yarp.Dashboard.Infrastructure.I18n";

    /// <summary>Chinese (Simplified) translation dictionary.</summary>
    public static readonly Dictionary<string, string> ZhCN;

    /// <summary>English translation dictionary.</summary>
    public static readonly Dictionary<string, string> EnUS;

    private static readonly Dictionary<string,string> SecurityKeys;
    private static readonly System.Text.RegularExpressions.Regex SecurityPattern;

    static DashboardI18n()
    {
        ZhCN = LoadLocale("zh-CN");
        EnUS = LoadLocale("en-US");
        SecurityKeys=ZhCN.Where(x=>x.Key.StartsWith("security.copy.",StringComparison.Ordinal)).ToDictionary(x=>x.Value,x=>x.Key,StringComparer.Ordinal);
        SecurityPattern=new System.Text.RegularExpressions.Regex(string.Join("|",SecurityKeys.Keys.OrderByDescending(x=>x.Length).Select(System.Text.RegularExpressions.Regex.Escape)),System.Text.RegularExpressions.RegexOptions.Compiled);
    }

    /// <summary>Returns the translation dictionary for the given locale.</summary>
    public static Dictionary<string, string> GetDict(string? locale)
    {
        return string.Equals(locale, "en-US", StringComparison.OrdinalIgnoreCase)
            ? EnUS
            : ZhCN;
    }

    /// <summary>Serializes the full translation dictionary to JSON for client-side consumption.</summary>
    public static string AllAsJson(string? locale)
    {
        var dict = GetDict(locale);
        return JsonSerializer.Serialize(dict);
    }

    // Only repository-owned static UI copy is passed here; user names and data are never translated.
    public static string SecurityLiteral(string? locale, string text)
    {
        if (!string.Equals(locale,"en-US",StringComparison.OrdinalIgnoreCase)) return text;
        return SecurityPattern.Replace(text,match=>EnUS.GetValueOrDefault(SecurityKeys[match.Value],match.Value));
    }

    private static Dictionary<string, string> LoadLocale(string locale)
    {
        var dict = new Dictionary<string, string>();
        var assembly = Assembly.GetExecutingAssembly();

        // MSBuild normalises folder names: zh-CN → zh_CN, en-US → en_US
        var localePath = locale.Replace('-', '_');

        foreach (var domain in DomainFiles)
        {
            var resourceName = $"{ResourcePrefix}.{localePath}.{domain}";
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                // Log a warning but continue — partial translation sets are acceptable
                Console.Error.WriteLine($"[DashboardI18n] Warning: embedded resource not found: {resourceName}");
                continue;
            }

            var domainDict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                ?? new Dictionary<string, string>();

            foreach (var kv in domainDict)
            {
                dict[kv.Key] = kv.Value;
            }
        }

        return dict;
    }

    private static readonly string[] DomainFiles =
    [
        "core.json",
        "security.json",
        "clusters.json",
        "routes.json",
        "logs.json",
        "config.json",
        "waf.json",
        "notif.json",
        "plugins.json",
        "stats.json",
        "policies.json",
        "ai.json",
    ];
}
