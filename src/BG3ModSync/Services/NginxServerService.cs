using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BG3ModSync.Models;

namespace BG3ModSync.Services;

public class NginxServerService : IDisposable
{
    private const string NginxDownloadUrl = "https://nginx.org/download/nginx-1.30.6.zip";
    private const string ConfigFileName = "bg3modsync_nginx.conf";

    private Process? _nginxProcess;
    private CancellationTokenSource? _logTailCts;
    private TcpListener? _telemetryListener;
    private int _internalTelemetryPort;
    private string? _activeNginxDir;
    public bool IsRunning => _nginxProcess != null && !_nginxProcess.HasExited;
    public int ActivePort { get; private set; } = 27000;
    public event Action<string>? OnClientHttpConnected;
    public event Action<ClientLobbyTelemetry>? OnClientTelemetryReceived;

    public static string LocateNginxDirectory()
    {
        // Use the isolated per-session runtime temp folder so no files clutter the .exe directory
        // and everything is automatically wiped when the program closes.
        string runtimeNginxDir = Path.Combine(RuntimeTempCleanupService.SessionRuntimeDir, "nginx");
        RuntimeTempCleanupService.TrackTempDirectory(runtimeNginxDir);
        return runtimeNginxDir;
    }

    public async Task<string> EnsurePortableNginxAsync(Action<string> logCallback)
    {
        string nginxDir = LocateNginxDirectory();
        string exePath = Path.Combine(nginxDir, "nginx.exe");
        string mimePath = Path.Combine(nginxDir, "conf", "mime.types");

        if (File.Exists(exePath) && File.Exists(mimePath))
        {
            return nginxDir;
        }

        Directory.CreateDirectory(nginxDir);
        Directory.CreateDirectory(Path.Combine(nginxDir, "conf"));

        // 1. Extract embedded nginx.exe and mime.types from single-file .exe resources
        var asm = typeof(NginxServerService).Assembly;
        bool extractedExe = await TryExtractEmbeddedResourceAsync(asm, "BG3ModSync.Embedded.nginx.exe", exePath);
        bool extractedMime = await TryExtractEmbeddedResourceAsync(asm, "BG3ModSync.Embedded.mime.types", mimePath);

        if (extractedExe && File.Exists(exePath))
        {
            RuntimeTempCleanupService.TrackTempFile(exePath);
            RuntimeTempCleanupService.TrackTempFile(mimePath);
            return nginxDir;
        }

        // 2. Fallback: check local workspace tools/nginx if running unpacked during development
        string baseDir = AppContext.BaseDirectory;
        string[] devCandidates =
        {
            Path.Combine(baseDir, "tools", "nginx"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "tools", "nginx")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools", "nginx"))
        };
        foreach (var candidate in devCandidates)
        {
            string candidateExe = Path.Combine(candidate, "nginx.exe");
            if (File.Exists(candidateExe))
            {
                File.Copy(candidateExe, exePath, overwrite: true);
                string candidateMime = Path.Combine(candidate, "conf", "mime.types");
                if (File.Exists(candidateMime))
                {
                    File.Copy(candidateMime, mimePath, overwrite: true);
                }
                return nginxDir;
            }
        }

        // 3. Final fallback: download portable Nginx if neither embedded resource nor dev folder exists
        logCallback($"[NGINX] Auto-downloading portable Nginx 1.30.6 to temporary runtime folder...");
        string toolsParent = RuntimeTempCleanupService.SessionRuntimeDir;
        string zipPath = Path.Combine(toolsParent, "nginx_portable.zip");
        RuntimeTempCleanupService.TrackTempFile(zipPath);

        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) })
        {
            var bytes = await http.GetByteArrayAsync(NginxDownloadUrl);
            await File.WriteAllBytesAsync(zipPath, bytes);
        }

        ZipFile.ExtractToDirectory(zipPath, toolsParent, overwriteFiles: true);
        try { File.Delete(zipPath); } catch { }

        string extracted = Path.Combine(toolsParent, "nginx-1.30.6");
        if (Directory.Exists(extracted))
        {
            if (Directory.Exists(nginxDir))
                Directory.Delete(nginxDir, recursive: true);
            Directory.Move(extracted, nginxDir);
        }

        logCallback($"[NGINX] Portable Nginx prepared in temporary runtime storage.");
        return nginxDir;
    }

    private static async Task<bool> TryExtractEmbeddedResourceAsync(System.Reflection.Assembly asm, string resourceName, string destPath)
    {
        try
        {
            await using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null) return false;

            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await stream.CopyToAsync(fs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int PickFreeTcpPort()
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port > 0 && port <= 65535) return port;
        }
        catch { }
        return 27000;
    }

    public async Task<bool> StartServerAsync(
        AppSettings settings,
        string modHashFilePath,
        List<ModHashEntry> entries,
        Action<string> logCallback,
        HostDirectEndpointsMetadata? hostMeta = null,
        bool useAutoPort = false)
    {
        string hostInfoPath = string.Empty;
        bool hadPreviousHostInfo = false;
        string previousHostInfo = string.Empty;
        bool hostInfoBackupReady = false;
        bool startupSucceeded = false;
        string confFilePath = string.Empty;
        bool hadPreviousConf = false;
        string previousConf = string.Empty;
        bool confBackupReady = false;

        try
        {

            StopServer(logCallback, silent: true);

            string nginxDir = await EnsurePortableNginxAsync(logCallback);
            _activeNginxDir = nginxDir;
            if (useAutoPort)
            {
                ActivePort = PickFreeTcpPort();
                logCallback($"[NGINX] Steam P2P Auto-Port enabled: OS assigned free ephemeral TCP port {ActivePort}.");
            }
            else
            {
                ActivePort = settings.NginxPort > 0 ? settings.NginxPort : 27000;
            }

            if (hostMeta != null)
            {
                hostMeta.NginxPort = ActivePort;
            }

            Directory.CreateDirectory(Path.Combine(nginxDir, "conf"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "logs"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp", "client_body_temp"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp", "proxy_temp"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp", "fastcgi_temp"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp", "uwsgi_temp"));
            Directory.CreateDirectory(Path.Combine(nginxDir, "temp", "scgi_temp"));

            string accessLogPath = Path.Combine(nginxDir, "logs", "bg3_access.log");
            try { File.WriteAllText(accessLogPath, "", new UTF8Encoding(false)); } catch { }

            // If modHashFilePath does not exist yet (e.g. while Host is still scanning files), create an empty placeholder
            if (string.IsNullOrWhiteSpace(modHashFilePath) || !File.Exists(modHashFilePath))
            {
                modHashFilePath = Path.Combine(nginxDir, "conf", "ModHash_pending.txt");
                try { await File.WriteAllTextAsync(modHashFilePath, "", new UTF8Encoding(false)); } catch { }
            }

            hostInfoPath = Path.Combine(nginxDir, "conf", "host_info.json");
            hadPreviousHostInfo = File.Exists(hostInfoPath);
            previousHostInfo = hadPreviousHostInfo
                ? await File.ReadAllTextAsync(hostInfoPath)
                : "";
            hostInfoBackupReady = true;
            if (hostMeta != null)
            {
                await File.WriteAllTextAsync(hostInfoPath, JsonSerializer.Serialize(hostMeta), new UTF8Encoding(false));
            }
            else
            {
                await File.WriteAllTextAsync(hostInfoPath, "{}", new UTF8Encoding(false));
            }

            StartInternalTelemetryListener();

            string configToken = Guid.NewGuid().ToString("N");
            string confContent = BuildNginxConfig(settings, modHashFilePath, hostInfoPath, entries, ActivePort, _internalTelemetryPort, configToken);
            confFilePath = Path.Combine(nginxDir, "conf", ConfigFileName);
            hadPreviousConf = File.Exists(confFilePath);
            previousConf = hadPreviousConf
                ? await File.ReadAllTextAsync(confFilePath)
                : "";
            confBackupReady = true;

            await File.WriteAllTextAsync(confFilePath, confContent, new UTF8Encoding(false));

            var testPsi = new ProcessStartInfo
            {
                FileName = Path.Combine(nginxDir, "nginx.exe"),
                Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName} -t",
                WorkingDirectory = nginxDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var testProc = Process.Start(testPsi);

            if (testProc == null)
            {

                StopServer(logCallback, silent: true);
                logCallback("[NGINX] ERROR: Could not start configuration test.");
                return false;
            }

            Task<string> testErrorTask = testProc.StandardError.ReadToEndAsync();
            Task<string> testOutputTask = testProc.StandardOutput.ReadToEndAsync();

            await testProc.WaitForExitAsync();

            string testError = await testErrorTask;
            string testOutput = await testOutputTask;

            if (testProc.ExitCode != 0)
            {

                StopServer(logCallback, silent: true);
                logCallback("[NGINX] ERROR: Initial configuration test failed.");

                if (!string.IsNullOrWhiteSpace(testError))
                    logCallback($"[NGINX] {testError.Trim()}");

                if (!string.IsNullOrWhiteSpace(testOutput))
                    logCallback($"[NGINX] {testOutput.Trim()}");

                return false;
            }

            logCallback("[NGINX] Initial configuration test successful.");


            logCallback($"[NGINX] Generated zero-copy Nginx configuration at: {confFilePath}");
            logCallback($"[NGINX] Direct file locations mapped from ModHash.txt (0 files copied to server storage).");

            if (!EnsureFirewallRule(Path.Combine(nginxDir, "nginx.exe"), ActivePort, RunFirewallProcess, logCallback))
            {
                StopServer(logCallback, silent: true);
                logCallback("[NGINX] ERROR: Firewall configuration failed. Startup aborted.");
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(nginxDir, "nginx.exe"),
                Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName}",
                WorkingDirectory = nginxDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            _nginxProcess = Process.Start(psi);
            await Task.Delay(500);

            if (_nginxProcess == null || _nginxProcess.HasExited)
            {
                string err = _nginxProcess != null
                    ? await _nginxProcess.StandardError.ReadToEndAsync()
                    : "Process failed to start";

                StopServer(logCallback, silent: true);

                logCallback($"[ERROR] Portable Nginx failed to start: {err}");
                return false;
            }

            // Verify HTTP health endpoint
            bool healthy = false;
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
            {
                for (int i = 0; i < 6; i++)
                {
                    try
                    {
                        var resp = await http.GetStringAsync($"http://127.0.0.1:{ActivePort}/health");
                        if (resp.Contains("OK", StringComparison.OrdinalIgnoreCase))
                        {
                            string receivedToken = await http.GetStringAsync(
                                $"http://127.0.0.1:{ActivePort}/__bg3modsync_config_check");
                            if (string.Equals(receivedToken.Trim(), configToken, StringComparison.Ordinal))
                            {
                                healthy = true;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        await Task.Delay(250);
                    }
                }
            }

            if (!healthy)
            {
                int failedPid = _nginxProcess?.Id ?? 0;

                StopServer(logCallback, silent: true);

                logCallback($"[ERROR] Nginx health check failed on port {ActivePort} (PID {failedPid}). Server stopped.");
                return false;
            }

            logCallback($"[NGINX] Portable Nginx HTTP Server is ONLINE on port {ActivePort} (PID {_nginxProcess.Id}).");


            StartAccessLogTailer(accessLogPath, logCallback);
            startupSucceeded = true;
            return true;

        }
        catch (Exception ex)
        {
            try
            {
                StopServer(logCallback, silent: true);
            }
            catch (Exception cleanupEx)
            {
                try { logCallback($"[NGINX] WARNING: Cleanup after startup failure failed: {cleanupEx.Message}"); } catch { }
            }
            logCallback($"[NGINX] ERROR: Unexpected startup failure: {ex.Message}");
            return false;
        }
        finally
        {
            if (!startupSucceeded && confBackupReady)
            {
                try
                {
                    if (hadPreviousConf)
                    {
                        await File.WriteAllTextAsync(
                            confFilePath,
                            previousConf,
                            new UTF8Encoding(false));
                    }
                    else if (File.Exists(confFilePath))
                    {
                        File.Delete(confFilePath);
                    }
                }
                catch (Exception restoreConfEx)
                {
                    try { logCallback($"[NGINX] ERROR restoring Nginx configuration after startup failure: {restoreConfEx.Message}"); } catch { }
                }
            }

            if (!startupSucceeded && hostInfoBackupReady)
            {
                try
                {
                    if (hadPreviousHostInfo)
                    {
                        await File.WriteAllTextAsync(
                            hostInfoPath,
                            previousHostInfo,
                            new UTF8Encoding(false));
                    }
                    else if (File.Exists(hostInfoPath))
                    {
                        File.Delete(hostInfoPath);
                    }
                }
                catch (Exception restoreEx)
                {
                    try { logCallback($"[NGINX] ERROR restoring host information after startup failure: {restoreEx.Message}"); } catch { }
                }
            }
        }
    }

    public async Task<bool> UpdateHostManifestAndReloadAsync(
        AppSettings settings,
        string modHashFilePath,
        List<ModHashEntry> entries,
        Action<string> logCallback,
        HostDirectEndpointsMetadata? hostMeta = null,
        bool useAutoPort = false)
    {
        int configuredPort = settings.NginxPort > 0 ? settings.NginxPort : 27000;
        bool portModeMismatch = useAutoPort
            ? (ActivePort == configuredPort)
            : (ActivePort != configuredPort);

        if (!IsRunning || string.IsNullOrEmpty(_activeNginxDir) || portModeMismatch)
        {
            return await StartServerAsync(settings, modHashFilePath, entries, logCallback, hostMeta, useAutoPort);
        }

        string nginxDir = _activeNginxDir;
        string hostInfoPath = Path.Combine(nginxDir, "conf", "host_info.json");
        string confFilePath = Path.Combine(nginxDir, "conf", ConfigFileName);

        bool hadPreviousHostInfo = false;
        string previousHostInfo = "";
        bool hostInfoBackupReady = false;

        bool hadPreviousConf = false;
        string previousConf = "";
        bool confBackupReady = false;
        bool reloadMayHaveBeenSent = false;

        async Task RestoreHostInfoAsync()
        {
            if (!hostInfoBackupReady)
                return;

            if (hadPreviousHostInfo)
            {
                await File.WriteAllTextAsync(
                    hostInfoPath,
                    previousHostInfo,
                    new UTF8Encoding(false));
            }
            else if (File.Exists(hostInfoPath))
            {
                File.Delete(hostInfoPath);
            }
        }

        async Task RestoreConfAsync()
        {
            if (!confBackupReady)
                return;

            if (hadPreviousConf)
            {
                await File.WriteAllTextAsync(
                    confFilePath,
                    previousConf,
                    new UTF8Encoding(false));
            }
            else if (File.Exists(confFilePath))
            {
                File.Delete(confFilePath);
            }
        }

        async Task ReloadRestoredConfigAsync()
        {
            if (!reloadMayHaveBeenSent || !IsRunning)
                return;

            var restorePsi = new ProcessStartInfo
            {
                FileName = Path.Combine(nginxDir, "nginx.exe"),
                Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName} -s reload",
                WorkingDirectory = nginxDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var restoreProc = Process.Start(restorePsi);

            if (restoreProc == null)
                throw new InvalidOperationException("Could not start rollback reload process.");

            await restoreProc.WaitForExitAsync();

            if (restoreProc.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Rollback reload failed with exit code {restoreProc.ExitCode}.");

            logCallback("[NGINX] Restored configuration reload signal sent.");
        }

        try
        {
            hadPreviousHostInfo = File.Exists(hostInfoPath);
            previousHostInfo = hadPreviousHostInfo
                ? await File.ReadAllTextAsync(hostInfoPath)
                : "";
            hostInfoBackupReady = true;

            if (_internalTelemetryPort <= 0)
                StartInternalTelemetryListener();

            string configToken = Guid.NewGuid().ToString("N");
            string confContent = BuildNginxConfig(
                settings, modHashFilePath, hostInfoPath, entries,
                ActivePort, _internalTelemetryPort, configToken);

            hadPreviousConf = File.Exists(confFilePath);
            previousConf = hadPreviousConf
                ? await File.ReadAllTextAsync(confFilePath)
                : "";
            confBackupReady = true;
            if (hostMeta != null)
            {
                hostMeta.NginxPort = ActivePort;
                await File.WriteAllTextAsync(
                    hostInfoPath,
                    JsonSerializer.Serialize(hostMeta),
                    new UTF8Encoding(false));
            }


            await File.WriteAllTextAsync(confFilePath, confContent, new UTF8Encoding(false));

            var testPsi = new ProcessStartInfo
            {
                FileName = Path.Combine(nginxDir, "nginx.exe"),
                Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName} -t",
                WorkingDirectory = nginxDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var testProc = Process.Start(testPsi);

            if (testProc == null)
            {
                try
                {
                    await RestoreConfAsync();
                }
                catch (Exception restoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
                }

                try
                {
                    await RestoreHostInfoAsync();
                }
                catch (Exception hostInfoRestoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
                }
                logCallback("[NGINX] ERROR: Could not start configuration test. Previous configuration restored.");
                return false;
            }

            Task<string> testErrorTask = testProc.StandardError.ReadToEndAsync();
            Task<string> testOutputTask = testProc.StandardOutput.ReadToEndAsync();

            await testProc.WaitForExitAsync();

            string testError = await testErrorTask;
            string testOutput = await testOutputTask;

            if (testProc.ExitCode != 0)
            {
                try
                {
                    await RestoreConfAsync();
                }
                catch (Exception restoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
                }

                try
                {
                    await RestoreHostInfoAsync();
                }
                catch (Exception hostInfoRestoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
                }
                logCallback("[NGINX] ERROR: Configuration test failed. Previous configuration restored.");

                if (!string.IsNullOrWhiteSpace(testError))
                    logCallback($"[NGINX] {testError.Trim()}");

                if (!string.IsNullOrWhiteSpace(testOutput))
                    logCallback($"[NGINX] {testOutput.Trim()}");

                return false;
            }

            logCallback("[NGINX] Configuration test successful.");
            var reloadPsi = new ProcessStartInfo
            {
                FileName = Path.Combine(nginxDir, "nginx.exe"),
                Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName} -s reload",
                WorkingDirectory = nginxDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var reloadProc = Process.Start(reloadPsi);

            if (reloadProc == null)
            {
                try
                {
                    await RestoreConfAsync();
                }
                catch (Exception restoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
                }

                try
                {
                    await RestoreHostInfoAsync();
                }
                catch (Exception hostInfoRestoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
                }
                logCallback("[NGINX] ERROR: Could not start reload process. Previous configuration restored.");
                return false;
            }

            reloadMayHaveBeenSent = true;
            Task<string> reloadErrorTask = reloadProc.StandardError.ReadToEndAsync();
            Task<string> reloadOutputTask = reloadProc.StandardOutput.ReadToEndAsync();

            await reloadProc.WaitForExitAsync();

            string reloadError = await reloadErrorTask;
            string reloadOutput = await reloadOutputTask;

            if (reloadProc.ExitCode != 0)
            {
                try
                {
                    await RestoreConfAsync();
                }
                catch (Exception restoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
                }

                try
                {
                    await RestoreHostInfoAsync();
                }
                catch (Exception hostInfoRestoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
                }
                logCallback($"[NGINX] ERROR: Reload failed (exit code {reloadProc.ExitCode}). Previous configuration restored.");

                if (!string.IsNullOrWhiteSpace(reloadError))
                    logCallback($"[NGINX] {reloadError.Trim()}");

                if (!string.IsNullOrWhiteSpace(reloadOutput))
                    logCallback($"[NGINX] {reloadOutput.Trim()}");

                return false;
            }

            bool configConfirmed = false;
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) })
            {
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        string receivedToken = await http.GetStringAsync(
                            $"http://127.0.0.1:{ActivePort}/__bg3modsync_config_check");
                        if (string.Equals(receivedToken.Trim(), configToken, StringComparison.Ordinal))
                        {
                            configConfirmed = true;
                            break;
                        }
                    }
                    catch
                    {
                    }

                    await Task.Delay(250);
                }
            }

            if (!configConfirmed)
            {
                logCallback("[NGINX] ERROR: New configuration was not confirmed by the local token check.");

                try
                {
                    await RestoreConfAsync();
                }
                catch (Exception restoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
                }

                try
                {
                    await RestoreHostInfoAsync();
                }
                catch (Exception hostInfoRestoreEx)
                {
                    logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
                }

                try
                {
                    await ReloadRestoredConfigAsync();
                }
                catch (Exception reloadRestoreEx)
                {
                    logCallback($"[NGINX] ERROR reloading restored configuration: {reloadRestoreEx.Message}");
                }

                return false;
            }

            logCallback("[NGINX] New configuration confirmed by local token check.");

            logCallback($"[NGINX] Reload signal sent successfully. Nginx process running: {IsRunning}. File entries: {entries.Count}, port: {ActivePort}.");

            return IsRunning;
        }
        catch (Exception ex)
        {
            try
            {
                await RestoreConfAsync();
                logCallback("[NGINX] Previous configuration restored after unexpected error.");
            }
            catch (Exception restoreEx)
            {
                logCallback($"[NGINX] ERROR restoring previous configuration: {restoreEx.Message}");
            }

            try
            {
                await RestoreHostInfoAsync();
                logCallback("[NGINX] Previous host information restored after unexpected error.");
            }
            catch (Exception hostInfoRestoreEx)
            {
                logCallback($"[NGINX] ERROR restoring host information: {hostInfoRestoreEx.Message}");
            }

            try
            {
                await ReloadRestoredConfigAsync();
            }
            catch (Exception reloadRestoreEx)
            {
                logCallback($"[NGINX] ERROR reloading restored configuration: {reloadRestoreEx.Message}");
            }

            logCallback($"[NGINX] ERROR: Unexpected update/reload failure: {ex.Message}");
            return false;
        }
    }

    private void StartInternalTelemetryListener()
    {
        try
        {
            if (_telemetryListener != null && _internalTelemetryPort > 0)
                return;

            _telemetryListener = new TcpListener(IPAddress.Loopback, 0);
            _telemetryListener.Start();
            _internalTelemetryPort = ((IPEndPoint)_telemetryListener.LocalEndpoint).Port;

            _ = Task.Run(async () =>
            {
                var listener = _telemetryListener;
                while (listener != null)
                {
                    TcpClient? client = null;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync();
                        _ = HandleTelemetryHttpClientAsync(client);
                    }
                    catch
                    {
                        client?.Dispose();
                        break;
                    }
                }
            });
        }
        catch
        {
            _internalTelemetryPort = 0;

        }
    }

    private async Task HandleTelemetryHttpClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 2000;
                client.SendTimeout = 2000;
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);

                string? requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                string remoteIp = "";
                string remotePort = "";
                string? headerLine;
                while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync()))
                {
                    if (headerLine.StartsWith("X-Real-IP:", StringComparison.OrdinalIgnoreCase))
                    {
                        remoteIp = headerLine.Substring("X-Real-IP:".Length).Trim();
                    }
                    else if (headerLine.StartsWith("X-Real-Port:", StringComparison.OrdinalIgnoreCase))
                    {
                        remotePort = headerLine.Substring("X-Real-Port:".Length).Trim();
                    }
                }

                string remoteEndpoint = !string.IsNullOrEmpty(remoteIp)
                    ? (!string.IsNullOrEmpty(remotePort) ? $"{remoteIp}:{remotePort}" : remoteIp)
                    : "";

                if (!string.IsNullOrEmpty(remoteIp) && remoteIp != "127.0.0.1")
                {
                    OnClientHttpConnected?.Invoke(remoteEndpoint);
                }

                // Parse ?data=<base64> or ?telemetry=<base64> from request line
                int qIdx = requestLine.IndexOf("?data=", StringComparison.Ordinal);
                int prefixLen = 6;
                if (qIdx < 0)
                {
                    qIdx = requestLine.IndexOf("?telemetry=", StringComparison.Ordinal);
                    prefixLen = 11;
                }

                if (qIdx >= 0)
                {
                    int start = qIdx + prefixLen;
                    int end = requestLine.IndexOf(' ', start);
                    if (end < 0) end = requestLine.Length;
                    int amp = requestLine.IndexOf('&', start);
                    if (amp >= start && amp < end) end = amp;

                    if (end > start)
                    {
                        string encoded = requestLine.Substring(start, end - start).Trim();
                        string b64 = Uri.UnescapeDataString(encoded);
                        byte[] jsonBytes = Convert.FromBase64String(b64);
                        var telemetry = JsonSerializer.Deserialize<ClientLobbyTelemetry>(jsonBytes);
                        if (telemetry != null)
                        {
                            // Stamp client's real source IP:Port observed by Nginx (never Host's listening ActivePort!)
                            if (!string.IsNullOrEmpty(remoteIp) && remoteIp != "127.0.0.1")
                            {
                                telemetry.IpAndPort = remoteEndpoint;
                            }
                            if (string.IsNullOrWhiteSpace(telemetry.ClientKey))
                            {
                                telemetry.ClientKey = telemetry.SteamId > 0 && telemetry.IsSteamMode
                                    ? $"steam_{telemetry.SteamId}"
                                    : (!string.IsNullOrWhiteSpace(telemetry.Name) ? $"ip_{telemetry.Name}" : $"ip_{remoteIp}");
                            }
                            OnClientTelemetryReceived?.Invoke(telemetry);
                        }
                    }
                }

                byte[] respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                await stream.WriteAsync(respBytes);
                await stream.FlushAsync();
            }
            catch
            {
                // Ignore malformed telemetry request
            }
        }
    }


    internal static string BuildNginxConfig(
        AppSettings settings,
        string modHashFilePath,
        string hostInfoFilePath,
        List<ModHashEntry> entries,
        int port,
        int internalTelemetryPort,
        string configToken)
    {
        if (string.IsNullOrEmpty(configToken) ||
            configToken.Length != 32 ||
            configToken.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new ArgumentException(
                "Config token must contain exactly 32 hexadecimal characters.",
                nameof(configToken));
        }

        if (port < 1 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(port),
                "Nginx port must be between 1 and 65535.");
        }

        if (internalTelemetryPort < 0 || internalTelemetryPort > 65535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(internalTelemetryPort),
                "Telemetry port must be between 0 and 65535.");
        }

        string modHashForward = Path.GetFullPath(modHashFilePath)
            .Replace('\\', '/');

        string hostInfoForward = Path.GetFullPath(hostInfoFilePath)
            .Replace('\\', '/');

        var sb = new StringBuilder();

        sb.AppendLine("worker_processes  4;");
        sb.AppendLine("error_log  logs/bg3_error.log notice;");
        sb.AppendLine("pid        logs/nginx.pid;");
        sb.AppendLine();
        sb.AppendLine("events {");
        sb.AppendLine("    worker_connections  1024;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("http {");
        sb.AppendLine("    include       mime.types;");
        sb.AppendLine("    default_type  application/octet-stream;");
        sb.AppendLine("    log_format    bg3sync '$remote_addr:$remote_port [$time_local] \"$request\" $status $body_bytes_sent';");
        sb.AppendLine("    access_log    logs/bg3_access.log bg3sync;");
        sb.AppendLine("    sendfile        on;");
        sb.AppendLine("    sendfile_max_chunk 0;");
        sb.AppendLine("    tcp_nopush      on;");
        sb.AppendLine("    tcp_nodelay     on;");
        sb.AppendLine("    output_buffers  4 2m;");
        sb.AppendLine("    keepalive_timeout  65;");
        sb.AppendLine("    keepalive_requests 100000;");
        sb.AppendLine("    client_body_temp_path temp/client_body_temp;");
        sb.AppendLine("    proxy_temp_path       temp/proxy_temp;");
        sb.AppendLine("    fastcgi_temp_path     temp/fastcgi_temp;");
        sb.AppendLine("    uwsgi_temp_path       temp/uwsgi_temp;");
        sb.AppendLine("    scgi_temp_path        temp/scgi_temp;");
        sb.AppendLine();
        sb.AppendLine("    server {");
        sb.AppendLine($"        listen       0.0.0.0:{port};");
        sb.AppendLine("        server_name  localhost;");
        sb.AppendLine("        charset      utf-8;");
        sb.AppendLine();

        sb.AppendLine("        location = /health {");
        sb.AppendLine("            default_type text/plain;");
        sb.AppendLine("            add_header X-Client-Endpoint \"$remote_addr:$remote_port\" always;");
        sb.AppendLine("            return 200 'BG3ModSync Nginx OK';");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        location = /__bg3modsync_config_check {");
        sb.AppendLine("            allow 127.0.0.1;");
        sb.AppendLine("            deny all;");
        sb.AppendLine("            default_type text/plain;");
        sb.AppendLine("            add_header Cache-Control \"no-store\" always;");
        sb.AppendLine($"            return 200 '{configToken}';");
        sb.AppendLine("        }");
        sb.AppendLine();

        if (internalTelemetryPort > 0)
        {
            sb.AppendLine("        location = /telemetry {");
            sb.AppendLine($"            proxy_pass http://127.0.0.1:{internalTelemetryPort};");
            sb.AppendLine("            proxy_http_version 1.1;");
            sb.AppendLine("            proxy_set_header Connection \"\";");
            sb.AppendLine("            proxy_set_header X-Real-IP $remote_addr;");
            sb.AppendLine("            proxy_set_header X-Real-Port $remote_port;");
            sb.AppendLine("            add_header X-Client-Endpoint \"$remote_addr:$remote_port\" always;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("        location = /host_info.json {");
        sb.AppendLine($"            alias \"{EscapeNginxQuotedValue(hostInfoForward)}\";");
        sb.AppendLine("            default_type application/json;");
        sb.AppendLine("            add_header Cache-Control \"no-cache, no-store, must-revalidate\";");
        sb.AppendLine("            add_header X-Client-Endpoint \"$remote_addr:$remote_port\" always;");
        sb.AppendLine("        }");
        sb.AppendLine();

        sb.AppendLine("        location = /ModHash.txt {");
        sb.AppendLine($"            alias \"{EscapeNginxQuotedValue(modHashForward)}\";");
        sb.AppendLine("            add_header Cache-Control \"no-cache, no-store, must-revalidate\";");
        sb.AppendLine("        }");
        sb.AppendLine();

        var registeredIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.DirectFilePath))
            {
                throw new InvalidOperationException(
                    $"Manifest entry '{entry.Key}' has no direct file path.");
            }

            string filePath = Path.GetFullPath(entry.DirectFilePath);

            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException(
                    $"Manifest file does not exist: {entry.Name}", filePath);
            }

            string? expectedPath = PathResolverService.ResolveLocalFilePath(
                entry.Type,
                entry.Name,
                PathResolverService.GetLarianBasePath(settings),
                PathResolverService.GetBg3InstallDir(settings));

            if (expectedPath == null || !File.Exists(expectedPath))
            {
                throw new InvalidOperationException(
                    $"Manifest entry '{entry.Key}' has an invalid or inaccessible local path.");
            }

            string expectedPhysicalPath = Path.GetFullPath(
                PathResolverService.ResolveRealFilePath(expectedPath));

            if (!string.Equals(
                expectedPhysicalPath,
                filePath,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Manifest entry '{entry.Key}' does not match its resolved local file.");
            }
            string relativeUrl = entry.GetNginxRelativeUrl();

            const string filePrefix = "/file/";
            if (!relativeUrl.StartsWith(filePrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Invalid file URL for manifest entry '{entry.Key}'.");
            }

            string fileId = relativeUrl.Substring(filePrefix.Length);

            if (fileId.Length != 64 ||
                fileId.Any(c => !Uri.IsHexDigit(c)))
            {
                throw new InvalidOperationException(
                    $"Invalid file ID for manifest entry '{entry.Key}'.");
            }

            if (!registeredIds.Add(fileId))
                continue;

            string nginxPath = filePath.Replace('\\', '/');

            sb.AppendLine($"        location = /file/{fileId} {{");
            sb.AppendLine($"            alias \"{EscapeNginxQuotedValue(nginxPath)}\";");
            sb.AppendLine("            default_type application/octet-stream;");
            sb.AppendLine("            add_header X-Content-Type-Options nosniff always;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }


    private static string EscapeNginxQuotedValue(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("$", "\\$");
    }


    private void StartAccessLogTailer(string accessLogPath, Action<string> logCallback)
    {
        _logTailCts?.Cancel();
        _logTailCts = new CancellationTokenSource();
        var token = _logTailCts.Token;

        _ = Task.Run(async () =>
        {
            long lastPos = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (File.Exists(accessLogPath))
                    {
                        using var fs = new FileStream(accessLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (fs.Length > lastPos)
                        {
                            fs.Seek(lastPos, SeekOrigin.Begin);
                            using var sr = new StreamReader(fs, Encoding.UTF8);
                            string? line;
                            while ((line = await sr.ReadLineAsync(token)) != null)
                            {
                                if (!string.IsNullOrWhiteSpace(line))
                                {
                                    string remoteEndpoint = "";
                                    string remoteIp = "";
                                    int spaceIdx = line.IndexOf(' ');
                                    if (spaceIdx > 0)
                                    {
                                        remoteEndpoint = line.Substring(0, spaceIdx).Trim();
                                        int cIdx = remoteEndpoint.LastIndexOf(':');
                                        remoteIp = cIdx > 0 ? remoteEndpoint.Substring(0, cIdx) : remoteEndpoint;
                                        if (!string.IsNullOrEmpty(remoteIp) && remoteIp != "127.0.0.1")
                                        {
                                            InvokeEventSafely(
                                                () => OnClientHttpConnected?.Invoke(remoteEndpoint),
                                                logCallback,
                                                "[NGINX] HTTP client event error");
                                        }
                                    }

                                    int telIdx = line.IndexOf("?telemetry=", StringComparison.Ordinal);
                                    if (telIdx >= 0)
                                    {
                                        int start = telIdx + 11;
                                        int end = line.IndexOf(' ', start);
                                        if (end > start)
                                        {
                                            string encoded = line.Substring(start, end - start).Trim();
                                            try
                                            {
                                                string b64 = Uri.UnescapeDataString(encoded);
                                                byte[] jsonBytes = Convert.FromBase64String(b64);
                                                var telemetry = JsonSerializer.Deserialize<ClientLobbyTelemetry>(jsonBytes);
                                                if (telemetry != null)
                                                {
                                                    if (!string.IsNullOrEmpty(remoteIp) && remoteIp != "127.0.0.1")
                                                    {
                                                        telemetry.IpAndPort = remoteEndpoint;
                                                    }
                                                    if (string.IsNullOrWhiteSpace(telemetry.ClientKey))
                                                    {
                                                        telemetry.ClientKey = telemetry.SteamId > 0
                                                            ? $"steam_{telemetry.SteamId}"
                                                            : (!string.IsNullOrEmpty(remoteIp) ? $"ip_{remoteIp}" : "client");
                                                    }
                                                    InvokeEventSafely(
                                                        () => OnClientTelemetryReceived?.Invoke(telemetry),
                                                        logCallback,
                                                        "[NGINX] Telemetry event error");
                                                }
                                            }
                                            catch { }
                                        }
                                    }

                                    if (!line.Contains("/health", StringComparison.Ordinal) &&
                                    !line.Contains("/telemetry", StringComparison.Ordinal) &&
                                    !line.Contains("/host_info.json", StringComparison.Ordinal))
                                    {
                                        string unescaped = Uri.UnescapeDataString(line);
                                        logCallback($"[NGINX-HTTP] {unescaped}");
                                    }
                                }
                            }
                            lastPos = fs.Position;
                        }
                    }
                }
                catch
                {
                    // Ignore transient file access errors
                }
                await Task.Delay(150, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }, token);
    }


    internal static void InvokeEventSafely(
        Action callback,
        Action<string> logCallback,
        string errorPrefix)
    {
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            logCallback($"{errorPrefix}: {ex.Message}");
        }
    }
    internal static bool EnsureFirewallRule(
        string nginxExePath,
        int port,
        Func<ProcessStartInfo, (bool Started, int ExitCode, string Output, string Error)> runProcess,
        Action<string> logCallback)
    {
        const string ruleName = "BG3ModSync Portable Nginx";

        try
        {
            if (port < 1 || port > 65535)
            {
                logCallback("[FIREWALL] ERROR: Invalid Nginx port.");
                return false;
            }

            string escapedExePath = nginxExePath.Replace("\"", "\\\"");

            var deletePsi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall delete rule name=\"{ruleName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            runProcess(deletePsi);

            var addPsi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments =
                    $"advfirewall firewall add rule " +
                    $"name=\"{ruleName}\" " +
                    $"dir=in action=allow " +
                    $"program=\"{escapedExePath}\" " +
                    $"protocol=TCP localport={port} " +
                    $"enable=yes profile=any",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var result = runProcess(addPsi);

            if (!result.Started)
            {
                logCallback("[FIREWALL] ERROR: Could not start netsh.");
                return false;
            }

            if (result.ExitCode == 0)
            {
                logCallback($"[FIREWALL] Rule configured for nginx.exe on TCP port {port}.");
                return true;
            }

            logCallback($"[FIREWALL] Could not configure firewall rule (exit code {result.ExitCode}).");

            if (!string.IsNullOrWhiteSpace(result.Error))
                logCallback($"[FIREWALL] {result.Error.Trim()}");

            if (!string.IsNullOrWhiteSpace(result.Output))
                logCallback($"[FIREWALL] {result.Output.Trim()}");

            return false;
        }
        catch (Exception ex)
        {
            logCallback($"[FIREWALL] ERROR: {ex.Message}");
            return false;
        }
    }

    private static (bool Started, int ExitCode, string Output, string Error) RunFirewallProcess(
        ProcessStartInfo psi)
        => RunFirewallProcess(psi, 15000);

    internal static (bool Started, int ExitCode, string Output, string Error) RunFirewallProcess(
        ProcessStartInfo psi,
        int timeoutMilliseconds)
    {
        if (timeoutMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));


        using var proc = Process.Start(psi);

        if (proc == null)
            return (false, -1, string.Empty, string.Empty);

        Task<string> outputTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMilliseconds))
        {
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit();

            string output = outputTask.GetAwaiter().GetResult();
            string error = errorTask.GetAwaiter().GetResult();

            string timeoutError = $"Process timed out after {timeoutMilliseconds} ms.";

            if (!string.IsNullOrWhiteSpace(error))
                timeoutError += Environment.NewLine + error.Trim();

            return (true, -1, output, timeoutError);
        }

        return (
            true,
            proc.ExitCode,
            outputTask.GetAwaiter().GetResult(),
            errorTask.GetAwaiter().GetResult());
    }

    private static void RemoveFirewallRule(Action<string>? logCallback)
        => RemoveFirewallRule(RunFirewallProcess, logCallback);

    internal static void RemoveFirewallRule(
        Func<ProcessStartInfo, (bool Started, int ExitCode, string Output, string Error)> runProcess,
        Action<string>? logCallback)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = "advfirewall firewall delete rule name=\"BG3ModSync Portable Nginx\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var result = runProcess(psi);

            if (!result.Started)
                return;

            if (result.ExitCode == 0)
                logCallback?.Invoke("[FIREWALL] Nginx firewall rule removed.");
            else
            {
                if (!string.IsNullOrWhiteSpace(result.Error))
                    logCallback?.Invoke($"[FIREWALL] Removal failed: {result.Error.Trim()}");
                else if (!string.IsNullOrWhiteSpace(result.Output))
                    logCallback?.Invoke($"[FIREWALL] Removal failed: {result.Output.Trim()}");
            }
        }
        catch (Exception ex)
        {
            logCallback?.Invoke($"[FIREWALL] Removal error: {ex.Message}");
        }
    }
    public void StopServer(Action<string>? logCallback = null, bool silent = false)
    {
        string nginxDir = string.Empty;
        string exePath = string.Empty;

        try
        {
            nginxDir = _activeNginxDir ?? LocateNginxDirectory();
            exePath = Path.Combine(nginxDir, "nginx.exe");
            try
            {
                _logTailCts?.Cancel();
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Log shutdown failed: {ex.Message}");
            }
            finally
            {
                _logTailCts = null;
            }

            try
            {
                _telemetryListener?.Stop();
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Telemetry shutdown failed: {ex.Message}");
            }
            finally
            {
                _telemetryListener = null;
                _internalTelemetryPort = 0;
            }

            try
            {
                if (File.Exists(exePath) &&
                    _nginxProcess != null &&
                    !_nginxProcess.HasExited)
                {
                    var stopPsi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = $"-p \"{nginxDir}\" -c conf/{ConfigFileName} -s stop",
                        WorkingDirectory = nginxDir,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using var stopProc = Process.Start(stopPsi);
                    stopProc?.WaitForExit(2000);
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Graceful Nginx shutdown failed: {ex.Message}");
            }

            try
            {
                if (_nginxProcess != null && !_nginxProcess.HasExited)
                {
                    _nginxProcess.Kill(entireProcessTree: true);
                    _nginxProcess.WaitForExit(1000);
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Nginx process cleanup failed: {ex.Message}");
            }
            finally
            {
                _nginxProcess = null;
            }

            try
            {
                foreach (var p in Process.GetProcessesByName("nginx"))
                {
                    try
                    {
                        string? fullPath = p.MainModule?.FileName;

                        if (fullPath != null &&
                            string.Equals(
                                Path.GetFullPath(fullPath),
                                Path.GetFullPath(exePath),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            p.WaitForExit(1000);
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible or already exited processes.
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Orphan process cleanup failed: {ex.Message}");
            }
        }
        finally
        {
            try
            {
                RemoveFirewallRule(logCallback);
            }
            catch (Exception ex)
            {
                if (!silent)
                    logCallback?.Invoke($"[WARN] Firewall cleanup failed: {ex.Message}");
            }

            if (!silent)
                logCallback?.Invoke("[NGINX] Portable Nginx HTTP server stopped.");
        }
    }
    public static List<string> GetLocalIpAddresses()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        ips.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch
        {
            // Ignore
        }
        if (ips.Count == 0) ips.Add("127.0.0.1");
        return ips.Distinct().ToList();
    }

    public void Dispose()
    {
        StopServer(silent: true);
    }
}
