using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Streaik.Tools;

/// <summary>Allocates provider function names without changing the identity used to call an MCP server.</summary>
public static class McpToolNames
{
    public readonly record struct Key(string Server, string Name);
    public readonly record struct Candidate(Key Identity, string ServerHint, string? StableSource = null);

    private const int MaxLength = 64;

    public static IReadOnlyDictionary<Key, string> Allocate(IEnumerable<Candidate> candidates, IEnumerable<string>? reserved = null)
    {
        // Allocate against the complete catalog, not in the order in which servers respond.
        var pending = candidates.OrderBy(item => item.Identity.Server, StringComparer.Ordinal)
            .ThenBy(item => item.Identity.Name, StringComparer.Ordinal).ThenBy(item => item.ServerHint, StringComparer.Ordinal)
            .DistinctBy(item => item.Identity).ToArray();
        var used = new HashSet<string>(reserved ?? [], StringComparer.Ordinal);
        var result = new Dictionary<Key, string>();

        Claim(item => Valid(item.Identity.Name) ? item.Identity.Name : null);
        Claim(item => Base(item.Identity.Name));
        Claim(item => Hint(item.ServerHint) is { Length: > 0 } hint
            ? Append(Base(item.Identity.Name), "_" + hint) : null);
        foreach (var item in pending.Where(item => !result.ContainsKey(item.Identity)))
        {
            var key = item.Identity;
            // Prefer the endpoint over the registration ID: changing how a server is installed
            // does not change the fallback name. Indistinguishable aliases are ordered by identity.
            var source = item.StableSource ?? key.Server;
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                source.Length.ToString(CultureInfo.InvariantCulture) + ":" + source + key.Name)));
            var stem = Base(key.Name);
            if (Hint(item.ServerHint) is { Length: > 0 } hint) stem = Append(stem, "_" + hint);
            var alias = Append(stem, "_" + digest[..16]);
            for (var index = 2; !used.Add(alias); index++)
                alias = Append(stem, "_" + digest[..16] + "_" + index.ToString(CultureInfo.InvariantCulture));
            result.Add(key, alias);
        }
        return result;

        void Claim(Func<Candidate, string?> getName)
        {
            foreach (var group in pending.Where(item => !result.ContainsKey(item.Identity))
                .Select(item => (item.Identity, Name: getName(item))).Where(item => item.Name is not null)
                .GroupBy(item => item.Name!, StringComparer.Ordinal))
                if (!group.Skip(1).Any() && used.Add(group.Key)) result.Add(group.First().Identity, group.Key);
        }
    }

    private static bool Start(char c) => char.IsAsciiLetter(c) || c == '_';
    private static bool Character(char c) => Start(c) || char.IsAsciiDigit(c) || c == '-';
    private static bool Valid(string name) => name.Length is > 0 and <= MaxLength && Start(name[0]) && name.All(Character)
        && !name.StartsWith("streaik_", StringComparison.Ordinal);
    private static string Crop(string value, int max) => value[..Math.Min(max, value.Length)];
    private static string Clean(string value) => new(value.Select(c => Character(c) ? c : '_').ToArray());
    private static string Base(string name)
    {
        var clean = Clean(name).Trim('_');
        return clean.Length == 0 ? "tool" : Crop(Start(clean[0]) && !clean.StartsWith("streaik_", StringComparison.Ordinal)
            ? clean : "tool_" + clean, MaxLength);
    }

    private static string Hint(string label) => Crop(Clean(Regex.Replace(label[(label.LastIndexOf('/') + 1)..],
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}", "")).Trim('_', '-'), 24);

    private static string Append(string stem, string suffix) => Crop(stem, MaxLength - suffix.Length) + suffix;
}
