using System.Diagnostics;
using BG3ModSync.Models;
using BG3ModSync.Services;

namespace BG3ModSync.Tests;

public class NginxConfigSecurityTests
{
    [Fact]
    public void BuildNginxConfig_ExposesOnlyExactFileRoutes()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string larianRoot = Path.Combine(temp.FullName, "Larian");
            AppSettings settings = CreateLarianSettings(larianRoot);
            string modFile = Path.Combine(larianRoot, "Mods", "Example.pak");
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(modFile, "test mod content");
            File.WriteAllText(manifest, "test manifest");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Hash = "0123456789abcdef",
                Name = "Example.pak",
                DirectFilePath = modFile
            };

            string expectedUrl = entry.GetNginxRelativeUrl();

            string config = NginxServerService.BuildNginxConfig(
                settings,
                manifest,
                hostInfo,
                new List<ModHashEntry> { entry },
                27000,
                0,
                "0123456789abcdef0123456789abcdef");

            Assert.Contains($"location = {expectedUrl} {{", config);
            Assert.Contains($"alias \"{Path.GetFullPath(modFile).Replace('\\', '/')}\";", config);

            Assert.DoesNotContain("/drive/", config);
            Assert.DoesNotContain("/larian/", config);
            Assert.DoesNotContain("/gamedata/", config);

            Assert.Contains("location = /health", config);
            Assert.Contains("location = /ModHash.txt", config);
            Assert.Contains("0123456789abcdef0123456789abcdef", config);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_DeduplicatesIdenticalFileRoutes()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string larianRoot = Path.Combine(temp.FullName, "Larian");
            AppSettings settings = CreateLarianSettings(larianRoot);
            string modFile = Path.Combine(larianRoot, "Mods", "Example.pak");
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(modFile, "test");
            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var first = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = modFile
            };

            var second = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = modFile
            };

            string url = first.GetNginxRelativeUrl();

            string config = NginxServerService.BuildNginxConfig(
                settings, manifest, hostInfo,
                new List<ModHashEntry> { first, second },
                27000, 0, "0123456789abcdef0123456789abcdef");

            Assert.Equal(1, config.Split($"location = {url} {{").Length - 1);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_RejectsMissingModFile()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Name = "Missing.pak",
                DirectFilePath = Path.Combine(temp.FullName, "Missing.pak")
            };

            Assert.Throws<FileNotFoundException>(() =>
                NginxServerService.BuildNginxConfig(
                    new AppSettings(), manifest, hostInfo,
                    new List<ModHashEntry> { entry },
                    27000, 0, "0123456789abcdef0123456789abcdef"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_RejectsEmptyDirectFilePath()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = ""
            };

            Assert.Throws<InvalidOperationException>(() =>
                NginxServerService.BuildNginxConfig(
                    new AppSettings(), manifest, hostInfo,
                    new List<ModHashEntry> { entry },
                    27000, 0, "0123456789abcdef0123456789abcdef"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_RejectsDirectFilePathOutsideAllowedRoot()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string larianRoot = Path.Combine(temp.FullName, "Larian");
            AppSettings settings = CreateLarianSettings(larianRoot);

            string allowedFile = Path.Combine(larianRoot, "Mods", "Example.pak");
            string outsideFile = Path.Combine(temp.FullName, "Outside.pak");
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(allowedFile, "allowed");
            File.WriteAllText(outsideFile, "outside");
            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = outsideFile
            };

            Assert.Throws<InvalidOperationException>(() =>
                NginxServerService.BuildNginxConfig(
                    settings, manifest, hostInfo,
                    new List<ModHashEntry> { entry },
                    27000, 0, "0123456789abcdef0123456789abcdef"));
        }
        finally
        {
            temp.Delete(true);
        }
    }
    [Fact]
    public void BuildNginxConfig_AllowsVortexPakSymlink()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string larianRoot = Path.Combine(temp.FullName, "Larian");
            AppSettings settings = CreateLarianSettings(larianRoot);

            string outsideDirectory = Path.Combine(temp.FullName, "Vortex");
            Directory.CreateDirectory(outsideDirectory);

            string externalPak = Path.Combine(outsideDirectory, "Example.pak");
            string linkPath = Path.Combine(larianRoot, "Mods", "Example.pak");
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(externalPak, "Vortex deployed PAK");
            File.CreateSymbolicLink(linkPath, externalPak);
            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = PathResolverService.ResolveRealFilePath(linkPath)
            };

            string config = NginxServerService.BuildNginxConfig(
                settings, manifest, hostInfo,
                new List<ModHashEntry> { entry },
                27000, 0, "0123456789abcdef0123456789abcdef");

            string expectedAlias = Path.GetFullPath(externalPak).Replace('\\', '/');

            Assert.Contains($"alias \"{expectedAlias}\";", config);
        }
        finally
        {
            temp.Delete(true);
        }
    }
    [Fact]
    public void BuildNginxConfig_EscapesSpecialCharactersInFilePath()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string specialDirectory = Path.Combine(temp.FullName, "Mod$Folder", "Larian");
            AppSettings settings = CreateLarianSettings(specialDirectory);
            string modFile = Path.Combine(specialDirectory, "Mods", "Example.pak");

            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(modFile, "test");
            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            var entry = new ModHashEntry
            {
                Type = "PAK",
                Name = "Example.pak",
                DirectFilePath = modFile
            };

            string config = NginxServerService.BuildNginxConfig(
                settings, manifest, hostInfo,
                new List<ModHashEntry> { entry },
                27000, 0, "0123456789abcdef0123456789abcdef");

            string expectedAlias = Path.GetFullPath(modFile)
                .Replace('\\', '/')
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("$", "\\$");

            Assert.Contains($"alias \"{expectedAlias}\";", config);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_RestrictsConfigCheckToLocalhost()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            string config = NginxServerService.BuildNginxConfig(
                new AppSettings(), manifest, hostInfo,
                new List<ModHashEntry>(),
                27000, 0, "0123456789abcdef0123456789abcdef");

            int locationStart = config.IndexOf(
                "location = /__bg3modsync_config_check {",
                StringComparison.Ordinal);

            Assert.True(locationStart >= 0);

            int locationEnd = config.IndexOf(
                "\n        }",
                locationStart,
                StringComparison.Ordinal);

            Assert.True(locationEnd > locationStart);

            string location = config.Substring(
                locationStart, locationEnd - locationStart);

            Assert.Contains("allow 127.0.0.1;", location);
            Assert.Contains("deny all;", location);
            Assert.DoesNotContain("allow all;", location);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_RestrictsTelemetryProxyToLoopback()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            string withoutTelemetry = NginxServerService.BuildNginxConfig(
                new AppSettings(), manifest, hostInfo,
                new List<ModHashEntry>(), 27000, 0, "0123456789abcdef0123456789abcdef");

            Assert.DoesNotContain("location = /telemetry", withoutTelemetry);

            string withTelemetry = NginxServerService.BuildNginxConfig(
                new AppSettings(), manifest, hostInfo,
                new List<ModHashEntry>(), 27000, 12345, "0123456789abcdef0123456789abcdef");

            Assert.Contains("location = /telemetry {", withTelemetry);
            Assert.Contains("proxy_pass http://127.0.0.1:12345;", withTelemetry);
            Assert.DoesNotContain("proxy_pass http://0.0.0.0:12345;", withTelemetry);
            Assert.DoesNotContain("proxy_pass http://localhost:12345;", withTelemetry);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void BuildNginxConfig_PreservesNetworkListenerBinding()
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            string config = NginxServerService.BuildNginxConfig(
                new AppSettings(), manifest, hostInfo,
                new List<ModHashEntry>(), 27000, 0, "0123456789abcdef0123456789abcdef");

            Assert.Contains("listen       0.0.0.0:27000;", config);
            Assert.DoesNotContain("listen       127.0.0.1:27000;", config);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234567890abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef!")]
    public void BuildNginxConfig_RejectsInvalidConfigToken(string token)
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            Assert.Throws<ArgumentException>(() =>
                NginxServerService.BuildNginxConfig(
                    new AppSettings(),
                    manifest,
                    hostInfo,
                    new List<ModHashEntry>(),
                    27000,
                    0,
                    token));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildNginxConfig_RejectsInvalidNginxPort(int port)
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                NginxServerService.BuildNginxConfig(
                    new AppSettings(),
                    manifest,
                    hostInfo,
                    new List<ModHashEntry>(),
                    port,
                    0,
                    "0123456789abcdef0123456789abcdef"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildNginxConfig_RejectsInvalidTelemetryPort(int telemetryPort)
    {
        var temp = Directory.CreateTempSubdirectory("BG3ModSyncTest_");

        try
        {
            string manifest = Path.Combine(temp.FullName, "ModHash.txt");
            string hostInfo = Path.Combine(temp.FullName, "host_info.json");

            File.WriteAllText(manifest, "test");
            File.WriteAllText(hostInfo, "{}");

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                NginxServerService.BuildNginxConfig(
                    new AppSettings(),
                    manifest,
                    hostInfo,
                    new List<ModHashEntry>(),
                    27000,
                    telemetryPort,
                    "0123456789abcdef0123456789abcdef"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void EnsureFirewallRule_ConfiguresExactTcpRule()
    {
        var calls = new List<ProcessStartInfo>();

        var result = NginxServerService.EnsureFirewallRule(
            @"C:\BG3\nginx.exe",
            27000,
            psi =>
            {
                calls.Add(psi);
                return (true, 0, "", "");
            },
            _ => { });

        Assert.True(result);
        Assert.Equal(2, calls.Count);
        Assert.Contains("delete rule", calls[0].Arguments);
        Assert.Contains("add rule", calls[1].Arguments);
        Assert.Contains(@"program=""C:\BG3\nginx.exe""", calls[1].Arguments);
        Assert.Contains("protocol=TCP localport=27000", calls[1].Arguments);
        Assert.Contains("enable=yes profile=any", calls[1].Arguments);
    }

    [Fact]
    public void EnsureFirewallRule_ReturnsFalseWhenAddFails()
    {
        int callCount = 0;
        var logs = new List<string>();

        var result = NginxServerService.EnsureFirewallRule(
            @"C:\BG3\nginx.exe",
            27000,
            _ =>
            {
                callCount++;
                return callCount == 1
                    ? (true, 0, "", "")
                    : (true, 1, "Access denied", "Firewall error");
            },
            logs.Add);

        Assert.False(result);
        Assert.Equal(2, callCount);
        Assert.Contains(logs, x => x.Contains("exit code 1"));
        Assert.Contains(logs, x => x.Contains("Access denied"));
        Assert.Contains(logs, x => x.Contains("Firewall error"));
    }

    [Fact]
    public void EnsureFirewallRule_RejectsInvalidPortWithoutStartingProcess()
    {
        bool processStarted = false;
        var logs = new List<string>();

        var result = NginxServerService.EnsureFirewallRule(
            @"C:\BG3\nginx.exe",
            65536,
            _ =>
            {
                processStarted = true;
                return (true, 0, "", "");
            },
            logs.Add);

        Assert.False(result);
        Assert.False(processStarted);
        Assert.Contains(logs, x => x.Contains("Invalid Nginx port"));
    }

    [Fact]
    public void RunFirewallProcess_KillsProcessAfterTimeout()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 6 127.0.0.1 > nul",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var result = NginxServerService.RunFirewallProcess(psi, 200);

        Assert.True(result.Started);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("timed out after 200 ms", result.Error);
    }

    [Fact]
    public void RunFirewallProcess_ReturnsSuccessfulExitCode()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c echo FirewallTest",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var result = NginxServerService.RunFirewallProcess(psi, 5000);

        Assert.True(result.Started);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("FirewallTest", result.Output);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RunFirewallProcess_RejectsInvalidTimeout(int timeout)
    {
        var psi = new ProcessStartInfo();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => NginxServerService.RunFirewallProcess(psi, timeout));
    }

    [Fact]
    public void RemoveFirewallRule_DeletesOnlyExactApplicationRule()
    {
        ProcessStartInfo? captured = null;
        var logs = new List<string>();

        NginxServerService.RemoveFirewallRule(
            psi =>
            {
                captured = psi;
                return (true, 0, "", "");
            },
            logs.Add);

        Assert.NotNull(captured);
        Assert.Equal("netsh", captured.FileName);
        Assert.Equal(
            "advfirewall firewall delete rule name=\"BG3ModSync Portable Nginx\"",
            captured.Arguments);
        Assert.Contains(
            logs,
            x => x.Contains("Nginx firewall rule removed"));
    }

    [Fact]
    public void RemoveFirewallRule_DoesNotLogSuccessWhenProcessFailsToStart()
    {
        var logs = new List<string>();

        NginxServerService.RemoveFirewallRule(
            _ => (false, -1, "", "Process start failed"),
            logs.Add);

        Assert.DoesNotContain(logs, x => x.Contains("removed"));
        Assert.Empty(logs);
    }

    [Fact]
    public void RemoveFirewallRule_LogsNetshFailure()
    {
        var logs = new List<string>();

        NginxServerService.RemoveFirewallRule(
            _ => (true, 1, "", "Access denied"),
            logs.Add);

        Assert.Contains(logs, x => x.Contains("Removal failed"));
        Assert.Contains(logs, x => x.Contains("Access denied"));
        Assert.DoesNotContain(logs, x => x.Contains("removed"));
    }

    [Fact]
    public void RemoveFirewallRule_LogsTimeoutFailure()
    {
        var logs = new List<string>();

        NginxServerService.RemoveFirewallRule(
            _ => (true, -1, "", "Process timed out after 15000 ms."),
            logs.Add);

        Assert.Contains(logs, x => x.Contains("Removal failed"));
        Assert.Contains(logs, x => x.Contains("timed out"));
        Assert.DoesNotContain(logs, x => x.Contains("removed"));
    }

    [Fact]
    public void InvokeEventSafely_LogsHttpEventFailure()
    {
        var logs = new List<string>();

        NginxServerService.InvokeEventSafely(
            () => throw new InvalidOperationException("HTTP handler failed"),
            logs.Add,
            "[NGINX] HTTP client event error");

        Assert.Contains(logs, x => x.Contains("HTTP client event error"));
        Assert.Contains(logs, x => x.Contains("HTTP handler failed"));
    }

    [Fact]
    public void InvokeEventSafely_LogsTelemetryEventFailure()
    {
        var logs = new List<string>();

        NginxServerService.InvokeEventSafely(
            () => throw new InvalidOperationException("Telemetry handler failed"),
            logs.Add,
            "[NGINX] Telemetry event error");

        Assert.Contains(logs, x => x.Contains("Telemetry event error"));
        Assert.Contains(logs, x => x.Contains("Telemetry handler failed"));
    }
    private static AppSettings CreateLarianSettings(string larianRoot)
    {
        Directory.CreateDirectory(Path.Combine(larianRoot, "Mods"));

        return new AppSettings
        {
            CustomLarianPath = larianRoot
        };
    }
}
