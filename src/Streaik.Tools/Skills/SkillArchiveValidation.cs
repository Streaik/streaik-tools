namespace Streaik.Tools;

public static class SkillArchiveValidation
{
    /// <summary>Validate the bundle with the same reader used when attaching a hosted skill.</summary>
    public static async Task<(string Name, string Description)> ReadMetadataAsync(Stream archive, long maxExpandedBytes, CancellationToken ct)
    {
        var skill = await SkillBundle.ReadAsync(archive, null, null, maxExpandedBytes, ct);
        return (skill.Name, skill.Description);
    }
}
