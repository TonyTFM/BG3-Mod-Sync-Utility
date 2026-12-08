using BG3ModSync.Services;

namespace BG3ModSync.Tests;

public class PathResolverServiceTests
{
    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsPakTraversal()
    {
        string root = CreateTempDirectory();

        try
        {
            Assert.Null(PathResolverService.ResolveLocalFilePath(
                "PAK", "..\\outside.pak", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsJsonOutsideScriptExtender()
    {
        string root = CreateTempDirectory();

        try
        {
            Assert.Null(PathResolverService.ResolveLocalFilePath(
                "JSON", "..\\outside.json", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsUnknownType()
    {
        string root = CreateTempDirectory();

        try
        {
            Assert.Null(PathResolverService.ResolveLocalFilePath(
                "UNKNOWN", "file.dat", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_ResolvesLoadOrderInsideLarianRoot()
    {
        string root = CreateTempDirectory();

        try
        {
            string expected = Path.GetFullPath(Path.Combine(
                root, "PlayerProfiles", "Public", "modsettings.lsx"));

            Assert.Equal(
                expected,
                PathResolverService.ResolveLocalFilePath(
                    "LOADORDER", "modsettings.lsx", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_ResolvesPakByFileName()
    {
        string root = CreateTempDirectory();

        try
        {
            string expected = Path.GetFullPath(Path.Combine(root, "Mods", "Example.pak"));

            Assert.Equal(
                expected,
                PathResolverService.ResolveLocalFilePath(
                    "PAK", "Example.pak", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsGameDataWithoutInstallDirectory()
    {
        string root = CreateTempDirectory();

        try
        {
            Assert.Null(PathResolverService.ResolveLocalFilePath(
                "GAMEDATA", @"\Baldurs Gate 3\bin\Example.dll", root, null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
    [Fact]
    public void ResolveLocalFilePath_RejectsJsonJunctionOutsideLarianRoot()
    {
        string root = CreateTempDirectory();
        string outside = CreateTempDirectory();

        try
        {
            string scriptExtender = Path.Combine(root, "Script Extender");
            Directory.CreateDirectory(scriptExtender);

            Directory.CreateSymbolicLink(
                Path.Combine(scriptExtender, "External"),
                outside);

            string? result = PathResolverService.ResolveLocalFilePath(
                "JSON",
                @"Script Extender\External\config.json",
                root,
                null);

            Assert.Null(result);
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsLoadOrderJunctionOutsideLarianRoot()
    {
        string root = CreateTempDirectory();
        string outside = CreateTempDirectory();

        try
        {
            string publicProfile = Path.Combine(
                root, "PlayerProfiles", "Public");

            Directory.CreateDirectory(Path.GetDirectoryName(publicProfile)!);

            Directory.CreateSymbolicLink(publicProfile, outside);

            string? result = PathResolverService.ResolveLocalFilePath(
                "LOADORDER",
                "modsettings.lsx",
                root,
                null);

            Assert.Null(result);
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_AllowsExternalVortexPakFileLink()
    {
        string root = CreateTempDirectory();
        string outside = CreateTempDirectory();

        try
        {
            string mods = Path.Combine(root, "Mods");
            Directory.CreateDirectory(mods);

            string externalPak = Path.Combine(outside, "Example.pak");
            File.WriteAllText(externalPak, "Vortex deployed PAK");

            string linkPath = Path.Combine(mods, "Example.pak");
            File.CreateSymbolicLink(linkPath, externalPak);

            string? result = PathResolverService.ResolveLocalFilePath(
                "PAK", "Example.pak", root, null);

            Assert.Equal(Path.GetFullPath(linkPath), result);
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsDanglingPakFileLink()
    {
        string root = CreateTempDirectory();
        string linkPath = Path.Combine(root, "Mods", "Broken.pak");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);

            File.CreateSymbolicLink(
                linkPath,
                Path.Combine(root, "Mods", "Missing.pak"));

            string? result = PathResolverService.ResolveLocalFilePath(
                "PAK", "Broken.pak", root, null);

            Assert.Null(result);
        }
        finally
        {
            File.Delete(linkPath);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveLocalFilePath_RejectsJsonTraversalOutsideScriptExtender()
    {
        string root = CreateTempDirectory();

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Script Extender"));
            Directory.CreateDirectory(Path.Combine(root, "Mods"));

            File.WriteAllText(
                Path.Combine(root, "Mods", "outside.json"),
                "{}");

            string? result = PathResolverService.ResolveLocalFilePath(
                "JSON",
                @"Script Extender\..\Mods\outside.json",
                root,
                null);

            Assert.Null(result);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}