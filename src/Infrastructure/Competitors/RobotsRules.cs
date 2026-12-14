using System.Globalization;
using System.Text.RegularExpressions;

namespace PricePred.Infrastructure.Competitors;

/// <summary>
/// The parts of robots.txt (RFC 9309) this client needs: the group for our product token, else the "*" group; Allow and Disallow
/// with "*" and "$" wildcards, where the longest matching rule wins and Allow wins a tie; and Crawl-delay.
/// </summary>
public sealed class RobotsRules
{
    private readonly IReadOnlyList<(bool Allow, int Length, Regex Pattern)> _rules;

    private RobotsRules(IReadOnlyList<(bool, int, Regex)> rules, TimeSpan? crawlDelay)
    {
        _rules = rules;
        CrawlDelay = crawlDelay;
    }

    public static readonly RobotsRules AllowAll = new(Array.Empty<(bool, int, Regex)>(), null);

    /// <summary>Used when a shop refuses to show its robots.txt: without the rules, nothing may be fetched.</summary>
    public static readonly RobotsRules DisallowAll = new(new[] { (false, 1, new Regex("^/", RegexOptions.CultureInvariant)) }, null);

    public TimeSpan? CrawlDelay { get; }

    /// <param name="productToken">Our user agent's product token, e.g. "PricePredCompetitorMonitor".</param>
    public static RobotsRules Parse(string text, string productToken)
    {
        var groups = new List<(List<string> Agents, List<(string Field, string Value)> Lines)>();
        (List<string> Agents, List<(string, string)> Lines)? current = null;
        bool lastWasAgent = false;

        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var field = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            if (field == "user-agent")
            {
                if (current is null || !lastWasAgent)
                {
                    current = (new List<string>(), new List<(string, string)>());
                    groups.Add(current.Value);
                }
                current.Value.Agents.Add(value.ToLowerInvariant());
                lastWasAgent = true;
            }
            else
            {
                lastWasAgent = false;
                current?.Lines.Add((field, value));
            }
        }

        var token = productToken.ToLowerInvariant();
        var mine = groups.Where(g => g.Agents.Any(a => a != "*" && token.StartsWith(a, StringComparison.Ordinal))).ToList();
        var chosen = mine.Count > 0 ? mine : groups.Where(g => g.Agents.Contains("*")).ToList();

        var rules = new List<(bool, int, Regex)>();
        TimeSpan? delay = null;
        foreach (var (field, value) in chosen.SelectMany(g => g.Lines))
        {
            if (field is "allow" or "disallow" && value.Length > 0)
                rules.Add((field == "allow", value.Length, ToRegex(value)));
            else if (field == "crawl-delay" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                delay = TimeSpan.FromSeconds(Math.Min(seconds, 3600));
        }
        return new RobotsRules(rules, delay);
    }

    /// <param name="pathAndQuery">For example "/ukr/product/x?id=1".</param>
    public bool IsAllowed(string pathAndQuery)
    {
        (bool Allow, int Length)? best = null;
        foreach (var (allow, length, pattern) in _rules)
        {
            if (!pattern.IsMatch(pathAndQuery)) continue;
            if (best is null || length > best.Value.Length || (length == best.Value.Length && allow)) best = (allow, length);
        }
        return best?.Allow ?? true;
    }

    private static Regex ToRegex(string rule)
    {
        var anchored = rule.EndsWith('$');
        var body = Regex.Escape(anchored ? rule[..^1] : rule).Replace(@"\*", ".*");
        return new Regex("^" + body + (anchored ? "$" : ""), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}
