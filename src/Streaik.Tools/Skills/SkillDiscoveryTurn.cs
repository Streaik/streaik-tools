using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Tools;

public sealed record DiscoverableSkill(string Id, string Name, string Description, string? DefaultVersion = null);
public sealed record SkillDiscoveryCatalog(IReadOnlyList<DiscoverableSkill> Skills, bool Incomplete = false)
{
    public const int Limit = 512;
}
public delegate Task<SkillDiscoveryCatalog> SkillCatalogReader(CancellationToken cancellationToken);

/// <summary>Catalog discovery and on-demand archive access, separate from configured skills.</summary>
internal sealed partial class SkillDiscoveryTurn(SkillCatalogReader? list, SkillArchiveResolver? resolve, HostedSearch search,
    string? model, ToolCaller caller, string prefix, bool readOnly) : IDisposable
{
    internal const string Discover = "discover_skills";
    internal const string Activate = "activate_discovered_skill";
    internal const string Read = "read_discovered_skill_resource";
    private const int ActivationLimit = 16;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, SkillToolSet> activated = new(StringComparer.Ordinal);
    private SkillDiscoveryCatalog? catalog;
    private int attempts;
    private long expandedRemaining = SkillToolSet.ExpandedBudget;
    private long downloadRemaining = ToolValidation.MaxInlineBytes;

    internal static HostedFunction Describe(string prefix, bool readOnly) => new(prefix + Discover,
        "Find skills in the caller's authorized catalog. Omit the query to browse." +
        (readOnly ? "" : " Use an exact returned skill_id to activate a skill."),
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"query":{"type":"string","maxLength":512},"limit":{"type":"integer","minimum":1,"maximum":20}},"additionalProperties":false}
        """));

    internal async Task<JsonElement> InvokeAsync(string name, JsonElement input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input.ValueKind != JsonValueKind.Object) throw new JsonException("Skill discovery requires an object.");
        if (name == Discover)
        {
            var query = input.TryGetProperty("query", out var q) ? ReadString(q, 512).Trim() : "";
            var limit = 10;
            if (input.TryGetProperty("limit", out var count) && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out limit) || limit is < 1 or > 20))
                throw new JsonException("Skill discovery limit must be between 1 and 20.");
            if (input.EnumerateObject().Any(option => option.Name is not ("query" or "limit"))) throw new JsonException("Unknown skill discovery option.");
            var snapshot = await SnapshotAsync(ct);
            var entries = snapshot.Skills;
            var selected = !string.IsNullOrEmpty(query) && entries.Count > 0 && await search.ResolveAsync(model, ct) is { } inference
                ? (await HostedSearch.SelectAsync(inference.Route, inference.Model, query,
                    "Select only relevant skills from the supplied catalog.", entries.Select(skill => new SearchEvidence(skill.Id, skill.Name, skill.Description, "skill")).ToArray(), limit, ct))
                    .Select(index => entries[index])
                : Lexical(entries, query);
            return JsonSerializer.SerializeToElement(new { skills = selected.Take(limit).Select(skill => new
                { skill_id = skill.Id, name = skill.Name, description = skill.Description, default_version = skill.DefaultVersion }), incomplete = snapshot.Incomplete });
        }

        if (readOnly) throw new UnauthorizedAccessException("Catalog skill activation and file reads are disabled.");
        var id = input.TryGetProperty("skill_id", out var value) ? ReadString(value, 1025) : "";
        await gate.WaitAsync(ct);
        try
        {
            if (!activated.TryGetValue(id, out var skill))
            {
                if (name != Activate) return Error("Activate this discovered skill before reading its resources.");
                var entry = (await LoadCatalogAsync(ct)).Skills.FirstOrDefault(item => item.Id == id);
                if (entry is null || resolve is null) return Error("Pass the exact skill_id of an accessible catalog skill.");
                if (attempts >= ActivationLimit || downloadRemaining <= 0 || expandedRemaining <= 0)
                    return Error("The catalog skill activation budget for this request was reached.");
                attempts++;
                var reference = new SkillReference { SkillId = entry.Id, Version = entry.DefaultVersion };
                var (bundle, remaining) = await SkillToolSet.LoadReferenceAsync(reference, resolve, expandedRemaining, downloadRemaining, ct);
                downloadRemaining = remaining;
                expandedRemaining -= bundle.ExpandedBytes;
                activated.Add(id, skill = SkillToolSet.FromBundle(bundle));
            }
            return skill.Invoke(name == Activate ? SkillToolSet.ActivateSkill : SkillToolSet.ReadSkillResource, caller, input, prefix + Read, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<SkillDiscoveryCatalog> SnapshotAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await LoadCatalogAsync(ct); }
        finally { gate.Release(); }
    }

    private async Task<SkillDiscoveryCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        if (catalog is not null) return catalog;
        var result = list is null || (!readOnly && resolve is null) ? new SkillDiscoveryCatalog([]) : await list(ct);
        ct.ThrowIfCancellationRequested();
        return catalog = new(result.Skills.Take(SkillDiscoveryCatalog.Limit).Where(skill => skill.Id is { Length: > 0 and <= 1025 })
            .DistinctBy(skill => skill.Id, StringComparer.Ordinal)
            .Select(skill => skill with { Name = Bound(skill.Name, 160), Description = Bound(skill.Description, 512),
                DefaultVersion = ValidVersion(skill.DefaultVersion) ? skill.DefaultVersion : null }).ToArray(),
            result.Incomplete || result.Skills.Count > SkillDiscoveryCatalog.Limit);
    }

    private static IEnumerable<DiscoverableSkill> Lexical(IReadOnlyList<DiscoverableSkill> entries, string query)
    {
        var words = Words().Matches(query).Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
        if (words.Length == 0) return entries;
        return entries.Select(skill => (Skill: skill, Score: words.Sum(word =>
                (skill.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
                (skill.Description.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0) +
                (skill.Id.Contains(word, StringComparison.OrdinalIgnoreCase) ? 2 : 0))))
            .Where(item => item.Score > 0).OrderByDescending(item => item.Score).Select(item => item.Skill);
    }

    private static string ReadString(JsonElement value, int limit) => value.ValueKind == JsonValueKind.String && value.GetString() is { } text
        && text.Length <= limit ? text : throw new JsonException("Invalid skill discovery argument.");
    private static string Bound(string text, int limit) => text.Length > limit ? text[..limit] : text;
    private static bool ValidVersion(string? version) => version is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(version)
        && version is not ("." or "..") && !version.Any(c => char.IsControl(c) || c is '/' or '\\');
    private static JsonElement Error(string message) => JsonSerializer.SerializeToElement(new { isError = true, error = message });
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();
    public void Dispose() => gate.Dispose();
}
