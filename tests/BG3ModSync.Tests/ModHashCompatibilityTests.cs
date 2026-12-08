using BG3ModSync.Models;
using BG3ModSync.Services;

namespace BG3ModSync.Tests;

public class ModHashCompatibilityTests
{
    [Fact]
    public void ParseModHashContent_SupportsLegacyThreeColumnFormat()
    {
        const string manifest =
            "{PAK} {0123456789abcdef} {Example.pak}";

        var entries = ModHashService.ParseModHashContent(manifest);

        var entry = Assert.Single(entries);

        Assert.Equal("PAK", entry.Type);
        Assert.Equal("0123456789abcdef", entry.Hash);
        Assert.Equal("Example.pak", entry.Name);
        Assert.Equal("", entry.DirectFilePath);
    }

    [Fact]
    public void ParseModHashContent_ReadsFourColumnFormat()
    {
        const string manifest =
            @"{PAK} {0123456789abcdef} {Example.pak} {C:\Mods\Example.pak}";

        var entries = ModHashService.ParseModHashContent(manifest);

        var entry = Assert.Single(entries);

        Assert.Equal(@"C:\Mods\Example.pak", entry.DirectFilePath);
    }

    [Fact]
    public void GetNginxRelativeUrl_NormalizesWindowsPath()
    {
        var first = new ModHashEntry
        {
            Type = "PAK",
            Name = "Example.pak",
            DirectFilePath = @"C:\Mods\Example.pak"
        };

        var second = new ModHashEntry
        {
            Type = "PAK",
            Name = "Example.pak",
            DirectFilePath = "c:/Mods/Example.pak"
        };

        Assert.Equal(
            first.GetNginxRelativeUrl(),
            second.GetNginxRelativeUrl());

        Assert.Matches(@"^/file/[0-9a-f]{64}$", first.GetNginxRelativeUrl());
    }

    [Fact]
    public void GetNginxRelativeUrl_RejectsInvalidPath()
    {
        var entry = new ModHashEntry
        {
            Type = "PAK",
            Name = "Example.pak",
            DirectFilePath = "relative/Example.pak"
        };

        Assert.Throws<InvalidOperationException>(
            () => entry.GetNginxRelativeUrl());
    }
}
