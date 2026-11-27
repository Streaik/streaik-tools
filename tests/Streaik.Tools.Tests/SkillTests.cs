using System.IO.Compression;
using System.Text;

namespace Streaik.Tools.Tests;

public sealed class SkillTests
{
    [Fact]
    public async Task InlineAndVersionedReferenceExposeReadOnlyResources()
    {
        var zip = Zip(("scripts/run.py", "print('hello')"), ("assets/picture.png", "xyz"));
        var definition = new SkillsToolDefinition
        {
            AllowedCallers = [ToolCaller.Direct],
            Skills = [Inline(zip), new SkillReference { SkillId = "provider/example", Version = "2" }]
        };
        MemoryStream? supplied = null;
        var skills = await SkillToolSet.LoadAsync(definition, (reference, _) =>
        {
            Assert.Equal("provider/example", reference.SkillId);
            Assert.Equal("2", reference.Version);
            supplied = new MemoryStream(zip);
            return ValueTask.FromResult<Stream>(supplied);
        });
        Assert.False(supplied!.CanRead);
        Assert.Equal(["demo", "provider/example"], skills.Catalog(ToolCaller.Direct).Select(x => x.Id));
        Assert.Equal(["activate_skill", "read_skill_resource"], skills.Describe(ToolCaller.Direct).Select(x => x.Name));
        Assert.Empty(skills.Describe(ToolCaller.Programmatic));

        var activation = skills.Invoke(SkillToolSet.ActivateSkill, ToolCaller.Direct, DescriptorTests.Element("""{"skill_id":"demo"}"""));
        var detail = activation.GetProperty("structuredContent").GetProperty("skill");
        Assert.Equal("Use the bundled notes.", detail.GetProperty("instructions").GetString());
        Assert.Equal("From YAML", detail.GetProperty("description").GetString());
        var script = skills.Invoke(SkillToolSet.ReadSkillResource, ToolCaller.Direct,
            DescriptorTests.Element("""{"skill_id":"provider/example","path":"scripts/run.py"}"""));
        Assert.Equal("print('hello')", script.GetProperty("structuredContent").GetProperty("skillResource").GetProperty("text").GetString());
        var image = skills.Invoke(SkillToolSet.ReadSkillResource, ToolCaller.Direct,
            DescriptorTests.Element("""{"skill_id":"demo","path":"assets/picture.png"}"""));
        Assert.Equal("eHl6", image.GetProperty("structuredContent").GetProperty("skillResource").GetProperty("data").GetString());

        var traversal = skills.Invoke(SkillToolSet.ReadSkillResource, ToolCaller.Direct,
            DescriptorTests.Element("""{"skill_id":"demo","path":"../SKILL.md"}"""));
        Assert.True(traversal.GetProperty("isError").GetBoolean());
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("notes\\file.txt")]
    [InlineData("notes/../../bad.txt")]
    public async Task UnsafeZipEntriesAreRejected(string path) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillToolSet.LoadAsync(new() { Skills = [Inline(Zip((path, "test")))] }));

    [Fact]
    public async Task DuplicateSkillIdsAndCaseFoldedZipPathsAreRejected()
    {
        var bundle = Inline(Zip());
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillToolSet.LoadAsync(new() { Skills = [bundle, bundle] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillToolSet.LoadAsync(new()
        { Skills = [Inline(Zip(("a.txt", "one"), ("A.txt", "two")))] }));
    }

    [Fact]
    public async Task InlineAggregateLimitsAreEnforcedBeforeOpeningArchives()
    {
        var large = new InlineSkill
        {
            Name = "demo", Description = "unused", Source = new() { Type = "base64", MediaType = "application/zip", Data = new string('A', 35_000_000) }
        };
        var error = await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => SkillToolSet.LoadAsync(new() { Skills = [large, large] }));
        Assert.Contains("50 MiB", error.Message);
        var whiteSpace = new InlineSkill
        {
            Name = "demo", Description = "unused", Source = new() { Type = "base64", MediaType = "application/zip", Data = "AQID" + new string('\n', 35_200_000) }
        };
        error = await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => SkillToolSet.LoadAsync(new() { Skills = [whiteSpace, whiteSpace] }));
        Assert.Contains("base64 limit", error.Message);
    }

    private static InlineSkill Inline(byte[] zip) => new()
    { Name = "Display", Description = "unused", Source = new() { Type = "base64", MediaType = "application/zip", Data = Convert.ToBase64String(zip) } };

    private static byte[] Zip(params (string Path, string Text)[] resources)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("SKILL.md", "---\nname: demo\ndescription: From YAML\n---\nUse the bundled notes.");
            foreach (var (path, text) in resources) Write(path, text);
            void Write(string path, string text)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return memory.ToArray();
    }
}
