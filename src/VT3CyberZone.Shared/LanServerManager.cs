using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VT3CyberZone.Shared.Lan;

internal sealed record HostMySqlConfig(
    string Host,
    int Port,
    string Database,
    string User,
    string Password,
    int ServerPort = LanDiscoveryProtocol.DefaultServerPort);

internal sealed record ServerConnectionResult(
    bool Connected,
    string ServerUrl,
    string DisplayLanUrl,
    string HostName,
    bool IsLocalHost,
    bool StartedByThisApp,
    string StatusMessage);

internal sealed record DiscoveredLanServer(
    string ServerUrl,
    string HostName,
    bool IsLocalMachine);

/// <summary>
/// Quản lý tự động dò tìm Server trong cùng Wi-Fi/LAN và tự khởi tạo Server cục bộ
/// khi chưa có máy nào chạy Server trong mạng.
/// </summary>
internal static class LanServerManager
{
    private const string ServerUserSecretsId = "vt3-cyberzone-server-local-development";

    private static readonly object ProcessLock = new();
    private static Process? _managedServerProcess;
    private static readonly HttpClient HealthHttpClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(1400)
    };

    public static bool IsHostingLocally
    {
        get
        {
            lock (ProcessLock)
            {
                return _managedServerProcess is { HasExited: false };
            }
        }
    }

    public static string? LastConnectedHostName { get; private set; }
    public static string? LastDisplayLanUrl { get; private set; }
    public static bool LastConnectedIsLocalHost { get; private set; }

    public static async Task<ServerConnectionResult> EnsureServerConnectedAsync(
        string? configuredUrl,
        bool allowAutoHost,
        Func<HostMySqlConfig?, string?, HostMySqlConfig?>? promptForMySqlConfig,
        Action<string>? onStatus,
        CancellationToken cancellationToken = default)
    {
        int defaultPort = LoadStoredConfig()?.ServerPort ?? LanDiscoveryProtocol.DefaultServerPort;
        string localLoopbackUrl = $"http://127.0.0.1:{defaultPort}";

        // 1. Kiểm tra nhanh xem máy hiện tại đã có Server chạy sẵn chưa
        onStatus?.Invoke("⏳ Đang kiểm tra Server cục bộ...");
        var localHealth = await CheckHealthAsync(localLoopbackUrl, TimeSpan.FromMilliseconds(700), cancellationToken);
        if (localHealth.IsHealthy)
        {
            var lanUrl = LanNetworkHelper.GetPrimaryDisplayLanUrl(defaultPort);
            RememberConnection(localHealth.HostName ?? Environment.MachineName, lanUrl, isLocalHost: true);
            return new ServerConnectionResult(
                Connected: true,
                ServerUrl: localLoopbackUrl,
                DisplayLanUrl: lanUrl,
                HostName: localHealth.HostName ?? Environment.MachineName,
                IsLocalHost: true,
                StartedByThisApp: IsHostingLocally,
                StatusMessage: $"🟢 Máy này đang làm Server Wi-Fi ({lanUrl})");
        }

        // 2. Nếu có địa chỉ LAN đã lưu (khác localhost), thử kiểm tra nhanh trong 800ms
        if (!string.IsNullOrWhiteSpace(configuredUrl)
            && Uri.TryCreate(configuredUrl.Trim(), UriKind.Absolute, out var configuredUri)
            && (configuredUri.Scheme == Uri.UriSchemeHttp || configuredUri.Scheme == Uri.UriSchemeHttps)
            && !LanNetworkHelper.IsLocalAddress(configuredUrl))
        {
            var normalizedConfigured = configuredUri.ToString().TrimEnd('/');
            onStatus?.Invoke($"⏳ Đang kiểm tra Server đã lưu ({normalizedConfigured})...");
            var configuredHealth = await CheckHealthAsync(normalizedConfigured, TimeSpan.FromMilliseconds(850), cancellationToken);
            if (configuredHealth.IsHealthy)
            {
                var hostName = configuredHealth.HostName ?? configuredUri.Host;
                RememberConnection(hostName, normalizedConfigured, isLocalHost: false);
                return new ServerConnectionResult(
                    Connected: true,
                    ServerUrl: normalizedConfigured,
                    DisplayLanUrl: normalizedConfigured,
                    HostName: hostName,
                    IsLocalHost: false,
                    StartedByThisApp: false,
                    StatusMessage: $"🟢 Đã kết nối Server Wi-Fi: {normalizedConfigured} ({hostName})");
            }
        }

        // 3. Quét Wi-Fi/LAN bằng UDP Broadcast tìm Server đang mở từ máy khác
        onStatus?.Invoke("📡 Đang dò tìm Server VT3 CyberZone trong cùng Wi-Fi...");
        var discovered = await DiscoverLanServerAsync(cancellationToken);
        if (discovered is not null)
        {
            var effectiveUrl = discovered.IsLocalMachine ? localLoopbackUrl : discovered.ServerUrl;
            RememberConnection(discovered.HostName, discovered.ServerUrl, discovered.IsLocalMachine);
            var msg = discovered.IsLocalMachine
                ? $"🟢 Máy này đang làm Server Wi-Fi ({discovered.ServerUrl})"
                : $"🟢 Tự động kết nối Server Wi-Fi: {discovered.ServerUrl} ({discovered.HostName})";

            return new ServerConnectionResult(
                Connected: true,
                ServerUrl: effectiveUrl,
                DisplayLanUrl: discovered.ServerUrl,
                HostName: discovered.HostName,
                IsLocalHost: discovered.IsLocalMachine,
                StartedByThisApp: IsHostingLocally,
                StatusMessage: msg);
        }

        if (!allowAutoHost)
        {
            return new ServerConnectionResult(
                Connected: false,
                ServerUrl: configuredUrl ?? localLoopbackUrl,
                DisplayLanUrl: configuredUrl ?? localLoopbackUrl,
                HostName: string.Empty,
                IsLocalHost: false,
                StartedByThisApp: false,
                StatusMessage: "⚠ Chưa tìm thấy Server nào trong cùng Wi-Fi.");
        }

        // 4. Không có Server nào trong Wi-Fi -> Máy này tự khởi tạo Server!
        return await StartLocalServerWithMutexAsync(promptForMySqlConfig, onStatus, cancellationToken);
    }

    public static async Task<DiscoveredLanServer?> DiscoverLanServerAsync(
        CancellationToken cancellationToken = default,
        int timeoutMs = 1700)
    {
        var requestBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(
                new LanDiscoverRequest(LanDiscoveryProtocol.DiscoverMagic, Environment.MachineName),
                LanDiscoveryProtocol.JsonOptions));

        var interfaces = LanNetworkHelper.GetActiveIpv4Interfaces();
        var clients = new List<(UdpClient Client, IPAddress BroadcastTarget)>();
        var candidateQueue = new ConcurrentQueue<LanServerAnnouncement>();
        var seenUrls = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // Tạo socket riêng cho từng card mạng IPv4 để tránh Windows chỉ broadcast qua card ảo
            foreach (var iface in interfaces)
            {
                try
                {
                    var client = new UdpClient(new IPEndPoint(iface.Address, 0))
                    {
                        EnableBroadcast = true
                    };
                    clients.Add((client, iface.BroadcastAddress));
                }
                catch
                {
                    // Bỏ qua card mạng không bind được
                }
            }

            // Luôn có thêm 1 socket fallback gửi 255.255.255.255
            try
            {
                var fallbackClient = new UdpClient(new IPEndPoint(IPAddress.Any, 0))
                {
                    EnableBroadcast = true
                };
                clients.Add((fallbackClient, IPAddress.Broadcast));
            }
            catch
            {
                // Ignore
            }

            if (clients.Count == 0)
            {
                return null;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeoutMs);

            // Lắng nghe phản hồi trên tất cả socket song song
            var receiveTasks = clients.Select(entry => Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var result = await entry.Client.ReceiveAsync(cts.Token);
                        var json = Encoding.UTF8.GetString(result.Buffer);
                        var announcement = JsonSerializer.Deserialize<LanServerAnnouncement>(
                            json,
                            LanDiscoveryProtocol.JsonOptions);

                        if (announcement is not null
                            && string.Equals(announcement.Magic, LanDiscoveryProtocol.AnnounceMagic, StringComparison.Ordinal))
                        {
                            candidateQueue.Enqueue(announcement);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Bỏ qua gói tin lỗi
                    }
                }
            }, cts.Token)).ToList();

            // Gửi 3 đợt broadcast cách nhau 420ms để chống rớt gói trên Wi-Fi
            var sendTask = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 3 && !cts.IsCancellationRequested; attempt++)
                {
                    foreach (var (client, target) in clients)
                    {
                        try
                        {
                            await client.SendAsync(
                                requestBytes,
                                requestBytes.Length,
                                new IPEndPoint(target, LanDiscoveryProtocol.DiscoveryUdpPort));

                            if (!target.Equals(IPAddress.Broadcast))
                            {
                                await client.SendAsync(
                                    requestBytes,
                                    requestBytes.Length,
                                    new IPEndPoint(IPAddress.Broadcast, LanDiscoveryProtocol.DiscoveryUdpPort));
                            }
                        }
                        catch
                        {
                            // Ignore per-interface send errors
                        }
                    }

                    try
                    {
                        await Task.Delay(420, cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, cts.Token);

            // Kiểm tra /health ngay khi có phản hồi đầu tiên thay vì chờ hết timeout
            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < timeoutMs && !cancellationToken.IsCancellationRequested)
            {
                while (candidateQueue.TryDequeue(out var announcement))
                {
                    var urls = new List<string>();
                    if (!string.IsNullOrWhiteSpace(announcement.ServerUrl))
                    {
                        urls.Add(announcement.ServerUrl.Trim().TrimEnd('/'));
                    }

                    if (announcement.CandidateUrls is not null)
                    {
                        foreach (var u in announcement.CandidateUrls)
                        {
                            if (!string.IsNullOrWhiteSpace(u))
                            {
                                urls.Add(u.Trim().TrimEnd('/'));
                            }
                        }
                    }

                    foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!seenUrls.TryAdd(url, 1))
                        {
                            continue;
                        }

                        var health = await CheckHealthAsync(url, TimeSpan.FromMilliseconds(1100), cancellationToken);
                        if (health.IsHealthy)
                        {
                            cts.Cancel();
                            return new DiscoveredLanServer(
                                ServerUrl: url,
                                HostName: health.HostName ?? announcement.HostName,
                                IsLocalMachine: LanNetworkHelper.IsLocalAddress(url));
                        }
                    }
                }

                await Task.Delay(60, cancellationToken);
            }

            cts.Cancel();
            try
            {
                await Task.WhenAll(receiveTasks.Append(sendTask));
            }
            catch
            {
                // Ignore cancellation exceptions
            }
        }
        finally
        {
            foreach (var (client, _) in clients)
            {
                try { client.Dispose(); } catch { }
            }
        }

        return null;
    }

    public static HostMySqlConfig? LoadStoredConfig()
    {
        try
        {
            var path = GetHostConfigFilePath();
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            var stored = JsonSerializer.Deserialize<StoredHostConfig>(json, LanDiscoveryProtocol.JsonOptions);
            if (stored is null)
                return null;

            var password = WindowsDpapi.UnprotectString(stored.ProtectedMySqlPassword);
            if (password is null)
                return null;

            return new HostMySqlConfig(
                Host: string.IsNullOrWhiteSpace(stored.MySqlHost) ? "127.0.0.1" : stored.MySqlHost,
                Port: stored.MySqlPort > 0 ? stored.MySqlPort : 3306,
                Database: string.IsNullOrWhiteSpace(stored.MySqlDatabase) ? "vt3_cyberzone_db" : stored.MySqlDatabase,
                User: string.IsNullOrWhiteSpace(stored.MySqlUser) ? "root" : stored.MySqlUser,
                Password: password,
                ServerPort: stored.ServerPort > 0 ? stored.ServerPort : LanDiscoveryProtocol.DefaultServerPort);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveStoredConfig(HostMySqlConfig config)
    {
        var path = GetHostConfigFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        StoredHostConfig? existing = null;
        if (File.Exists(path))
        {
            try
            {
                existing = JsonSerializer.Deserialize<StoredHostConfig>(
                    File.ReadAllText(path),
                    LanDiscoveryProtocol.JsonOptions);
            }
            catch
            {
                existing = null;
            }
        }

        var jwtKey = WindowsDpapi.UnprotectString(existing?.ProtectedJwtKey);
        if (string.IsNullOrWhiteSpace(jwtKey) || Encoding.UTF8.GetByteCount(jwtKey) < 32)
        {
            jwtKey = GenerateJwtKey();
        }

        var updated = new StoredHostConfig(
            MySqlHost: string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim(),
            MySqlPort: config.Port > 0 ? config.Port : 3306,
            MySqlDatabase: string.IsNullOrWhiteSpace(config.Database) ? "vt3_cyberzone_db" : config.Database.Trim(),
            MySqlUser: string.IsNullOrWhiteSpace(config.User) ? "root" : config.User.Trim(),
            ProtectedMySqlPassword: WindowsDpapi.ProtectString(config.Password),
            ProtectedJwtKey: WindowsDpapi.ProtectString(jwtKey),
            ServerPort: config.ServerPort > 0 ? config.ServerPort : LanDiscoveryProtocol.DefaultServerPort);

        File.WriteAllText(
            path,
            JsonSerializer.Serialize(updated, new JsonSerializerOptions(LanDiscoveryProtocol.JsonOptions)
            {
                WriteIndented = true
            }));
    }

    public static void StopManagedServer()
    {
        lock (ProcessLock)
        {
            if (_managedServerProcess is null)
                return;

            try
            {
                if (!_managedServerProcess.HasExited)
                {
                    _managedServerProcess.Kill(entireProcessTree: true);
                    _managedServerProcess.WaitForExit(3000);
                }
            }
            catch
            {
                // Ignore cleanup error
            }
            finally
            {
                try { _managedServerProcess.Dispose(); } catch { }
                _managedServerProcess = null;
            }
        }
    }

    public static async Task<(bool IsHealthy, string? HostName)> CheckHealthAsync(
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            var url = baseUrl.TrimEnd('/') + "/health";
            using var response = await HealthHttpClient.GetAsync(url, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return (false, null);
            }

            var content = await response.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(content);
            var isOk = doc.RootElement.TryGetProperty("status", out var statusProp)
                && string.Equals(statusProp.GetString(), "ok", StringComparison.OrdinalIgnoreCase);

            string? hostName = null;
            if (doc.RootElement.TryGetProperty("hostName", out var hostProp))
            {
                hostName = hostProp.GetString();
            }

            return (isOk, hostName);
        }
        catch
        {
            return (false, null);
        }
    }

    private static async Task<FileStream?> AcquireStartupFileLockAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VT3CyberZone",
            "autohost.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(200, cancellationToken);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static async Task<ServerConnectionResult> StartLocalServerWithMutexAsync(
        Func<HostMySqlConfig?, string?, HostMySqlConfig?>? promptForMySqlConfig,
        Action<string>? onStatus,
        CancellationToken cancellationToken)
    {
        using var startupLock = await AcquireStartupFileLockAsync(TimeSpan.FromSeconds(15), cancellationToken);
        {
            int serverPort = LoadStoredConfig()?.ServerPort ?? LanDiscoveryProtocol.DefaultServerPort;
            string localUrl = $"http://127.0.0.1:{serverPort}";

            // Kiểm tra lại sau khi lấy mutex (tránh 2 app mở cùng lúc trên 1 máy)
            var recheck = await CheckHealthAsync(localUrl, TimeSpan.FromMilliseconds(700), cancellationToken);
            if (recheck.IsHealthy)
            {
                var lanUrl = LanNetworkHelper.GetPrimaryDisplayLanUrl(serverPort);
                RememberConnection(recheck.HostName ?? Environment.MachineName, lanUrl, isLocalHost: true);
                return new ServerConnectionResult(
                    Connected: true,
                    ServerUrl: localUrl,
                    DisplayLanUrl: lanUrl,
                    HostName: recheck.HostName ?? Environment.MachineName,
                    IsLocalHost: true,
                    StartedByThisApp: IsHostingLocally,
                    StatusMessage: $"🟢 Máy này đang làm Server Wi-Fi ({lanUrl})");
            }

            var launchSpec = LocateServerLaunchSpec();
            if (launchSpec is null)
            {
                return new ServerConnectionResult(
                    Connected: false,
                    ServerUrl: localUrl,
                    DisplayLanUrl: localUrl,
                    HostName: string.Empty,
                    IsLocalHost: false,
                    StartedByThisApp: false,
                    StatusMessage: "⚠ Không tìm thấy VT3CyberZone.Server trên máy này. Đang chờ Server khác trong Wi-Fi...");
            }

            var storedConfig = LoadStoredConfig();
            bool hasUserSecrets = HasConfiguredServerUserSecrets();
            string? lastError = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                HostMySqlConfig? activeConfig = storedConfig;
                bool useUserSecrets = hasUserSecrets && activeConfig is null && attempt == 0;

                if (activeConfig is null && !useUserSecrets)
                {
                    if (promptForMySqlConfig is null)
                    {
                        return new ServerConnectionResult(
                            Connected: false,
                            ServerUrl: localUrl,
                            DisplayLanUrl: localUrl,
                            HostName: string.Empty,
                            IsLocalHost: false,
                            StartedByThisApp: false,
                            StatusMessage: "⚠ Chưa cấu hình MySQL để tự tạo Server. Đang chờ Server khác trong Wi-Fi...");
                    }

                    onStatus?.Invoke("⚙ Chưa thấy Server trong Wi-Fi — Cần cấu hình MySQL 1 lần để làm Máy Chủ...");
                    activeConfig = promptForMySqlConfig(storedConfig, lastError);
                    if (activeConfig is null)
                    {
                        return new ServerConnectionResult(
                            Connected: false,
                            ServerUrl: localUrl,
                            DisplayLanUrl: localUrl,
                            HostName: string.Empty,
                            IsLocalHost: false,
                            StartedByThisApp: false,
                            StatusMessage: "⏳ Đang chờ Server từ máy khác trong cùng Wi-Fi...");
                    }

                    SaveStoredConfig(activeConfig);
                    storedConfig = activeConfig;
                }

                serverPort = activeConfig?.ServerPort ?? LanDiscoveryProtocol.DefaultServerPort;
                localUrl = $"http://127.0.0.1:{serverPort}";
                onStatus?.Invoke("🚀 Chưa thấy Server trong Wi-Fi — Đang tự khởi tạo Server trên máy này...");

                var startOutcome = await LaunchAndWaitServerAsync(
                    launchSpec,
                    activeConfig,
                    useUserSecrets,
                    serverPort,
                    cancellationToken);

                if (startOutcome.Success)
                {
                    var lanUrl = LanNetworkHelper.GetPrimaryDisplayLanUrl(serverPort);
                    RememberConnection(Environment.MachineName, lanUrl, isLocalHost: true);
                    return new ServerConnectionResult(
                        Connected: true,
                        ServerUrl: localUrl,
                        DisplayLanUrl: lanUrl,
                        HostName: Environment.MachineName,
                        IsLocalHost: true,
                        StartedByThisApp: true,
                        StatusMessage: $"🟢 Đã tự khởi tạo Server Wi-Fi: {lanUrl}");
                }

                lastError = startOutcome.ErrorMessage;
                // Nếu lần đầu thất bại (vd sai mật khẩu MySQL) và có callback prompt thì cho nhập lại 1 lần
                if (promptForMySqlConfig is not null && attempt == 0)
                {
                    storedConfig = null;
                    hasUserSecrets = false;
                    continue;
                }

                return new ServerConnectionResult(
                    Connected: false,
                    ServerUrl: localUrl,
                    DisplayLanUrl: localUrl,
                    HostName: string.Empty,
                    IsLocalHost: false,
                    StartedByThisApp: false,
                    StatusMessage: $"⚠ Không thể tự khởi tạo Server: {lastError}");
            }

            return new ServerConnectionResult(
                Connected: false,
                ServerUrl: localUrl,
                DisplayLanUrl: localUrl,
                HostName: string.Empty,
                IsLocalHost: false,
                StartedByThisApp: false,
                StatusMessage: $"⚠ Không thể tự khởi tạo Server: {lastError ?? "Lỗi không xác định."}");
        }
    }

    private static async Task<(bool Success, string? ErrorMessage)> LaunchAndWaitServerAsync(
        ServerLaunchSpec spec,
        HostMySqlConfig? config,
        bool useUserSecrets,
        int serverPort,
        CancellationToken cancellationToken)
    {
        StopManagedServer();

        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            Arguments = spec.Arguments,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{serverPort}";
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        if (!useUserSecrets && config is not null)
        {
            var escapedPwd = config.Password.Replace("\"", "\"\"");
            startInfo.Environment["ConnectionStrings__DefaultConnection"] =
                $"Server={config.Host};Port={config.Port};Database={config.Database};User={config.User};Password=\"{escapedPwd}\"";

            var jwtKey = LoadOrCreatePersistentJwtKey();
            startInfo.Environment["Jwt__Key"] = jwtKey;
            startInfo.Environment["Jwt__Issuer"] = "VT3CyberZone";
            startInfo.Environment["Jwt__Audience"] = "VT3CyberZone.Clients";
        }

        var outputLines = new ConcurrentQueue<string>();
        Process process;
        try
        {
            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    outputLines.Enqueue(e.Data);
                    while (outputLines.Count > 30) outputLines.TryDequeue(out string? _);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    outputLines.Enqueue(e.Data);
                    while (outputLines.Count > 30) outputLines.TryDequeue(out string? _);
                }
            };

            if (!process.Start())
            {
                process.Dispose();
                return (false, "Không thể khởi chạy tiến trình Server.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi khởi chạy tiến trình Server: {ex.Message}");
        }

        lock (ProcessLock)
        {
            _managedServerProcess = process;
        }

        string healthUrl = $"http://127.0.0.1:{serverPort}";
        var sw = Stopwatch.StartNew();
        // Chờ tối đa 35s (trường hợp dotnet run cần biên dịch lần đầu)
        while (sw.Elapsed < TimeSpan.FromSeconds(35) && !cancellationToken.IsCancellationRequested)
        {
            if (process.HasExited)
            {
                var summary = SummarizeServerFailure(outputLines);
                StopManagedServer();
                return (false, summary);
            }

            var health = await CheckHealthAsync(healthUrl, TimeSpan.FromMilliseconds(900), cancellationToken);
            if (health.IsHealthy)
            {
                return (true, null);
            }

            await Task.Delay(450, cancellationToken);
        }

        var timeoutSummary = SummarizeServerFailure(outputLines);
        StopManagedServer();
        return (false, string.IsNullOrWhiteSpace(timeoutSummary)
            ? "Quá thời gian chờ Server khởi động (kiểm tra dịch vụ MySQL 8 đang chạy và mật khẩu đúng)."
            : timeoutSummary);
    }

    private static string SummarizeServerFailure(ConcurrentQueue<string> lines)
    {
        var all = string.Join(" | ", lines);
        if (all.Contains("Access denied for user", StringComparison.OrdinalIgnoreCase))
            return "Sai mật khẩu hoặc tài khoản MySQL.";
        if (all.Contains("Unable to connect to any of the specified MySQL hosts", StringComparison.OrdinalIgnoreCase)
            || all.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
            return "Không kết nối được MySQL (hãy kiểm tra dịch vụ MySQL 8 đã bật chưa).";
        if (all.Contains("Unknown database", StringComparison.OrdinalIgnoreCase))
            return "Chưa có database vt3_cyberzone_db trên MySQL (hãy import file vt3_cyberzone_db.sql trước).";
        if (all.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
            return "Cổng 5121 đang bị ứng dụng khác chiếm dụng.";
        if (all.Contains("Missing ConnectionStrings:DefaultConnection", StringComparison.OrdinalIgnoreCase))
            return "Chưa cấu hình chuỗi kết nối MySQL.";
        if (all.Contains("Jwt:Key", StringComparison.OrdinalIgnoreCase))
            return "Chưa cấu hình Jwt:Key cho Server.";

        var lastLine = lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
        return string.IsNullOrWhiteSpace(lastLine)
            ? "Server dừng đột ngột khi khởi động (kiểm tra MySQL 8)."
            : lastLine.Length > 180 ? lastLine[..180] : lastLine;
    }

    private sealed record ServerLaunchSpec(string FileName, string Arguments, string WorkingDirectory);

    private static ServerLaunchSpec? LocateServerLaunchSpec()
    {
        var baseDir = AppContext.BaseDirectory;

        // 1. Bản đóng gói (published): VT3CyberZone.Server.exe nằm cạnh app hoặc trong thư mục Server\
        string[] packagedExeCandidates =
        [
            Path.Combine(baseDir, "VT3CyberZone.Server.exe"),
            Path.Combine(baseDir, "Server", "VT3CyberZone.Server.exe")
        ];
        foreach (var exe in packagedExeCandidates)
        {
            if (File.Exists(exe))
            {
                return new ServerLaunchSpec(exe, string.Empty, Path.GetDirectoryName(exe)!);
            }
        }

        string? dotnetExe = FindDotnetExecutable(baseDir);

        // 2. Bản đóng gói dạng .dll
        string[] packagedDllCandidates =
        [
            Path.Combine(baseDir, "VT3CyberZone.Server.dll"),
            Path.Combine(baseDir, "Server", "VT3CyberZone.Server.dll")
        ];
        if (!string.IsNullOrWhiteSpace(dotnetExe))
        {
            foreach (var dll in packagedDllCandidates)
            {
                if (File.Exists(dll))
                {
                    return new ServerLaunchSpec(dotnetExe, $"\"{dll}\"", Path.GetDirectoryName(dll)!);
                }
            }
        }

        // 3. Môi trường source code (dev): đi ngược lên tối đa 6 cấp tìm src\VT3CyberZone.Server\VT3CyberZone.Server.csproj
        var current = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 7 && current is not null; depth++, current = current.Parent)
        {
            string[] csprojCandidates =
            [
                Path.Combine(current.FullName, "src", "VT3CyberZone.Server", "VT3CyberZone.Server.csproj"),
                Path.Combine(current.FullName, "VT3CyberZone.Server", "VT3CyberZone.Server.csproj")
            ];

            foreach (var csproj in csprojCandidates)
            {
                if (!File.Exists(csproj))
                    continue;

                var serverDir = Path.GetDirectoryName(csproj)!;
                if (!string.IsNullOrWhiteSpace(dotnetExe))
                {
                    return new ServerLaunchSpec(
                        dotnetExe,
                        $"run --project \"{csproj}\" --no-launch-profile -p:UseAppHost=false",
                        serverDir);
                }

                // Nếu không có dotnet CLI trong PATH, thử exe đã build sẵn trong bin/
                string[] builtExeCandidates =
                [
                    Path.Combine(serverDir, "bin", "Debug", "net10.0", "VT3CyberZone.Server.exe"),
                    Path.Combine(serverDir, "bin", "Release", "net10.0", "VT3CyberZone.Server.exe")
                ];
                foreach (var builtExe in builtExeCandidates)
                {
                    if (File.Exists(builtExe))
                    {
                        return new ServerLaunchSpec(builtExe, string.Empty, serverDir);
                    }
                }
            }
        }

        return null;
    }

    private static string? FindDotnetExecutable(string startDir)
    {
        // Tìm trong PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "dotnet.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore invalid PATH segments
            }
        }

        // Tìm thư mục .dotnet nằm cạnh repo (giống Chay-App.bat)
        var current = new DirectoryInfo(startDir);
        for (int depth = 0; depth < 7 && current is not null; depth++, current = current.Parent)
        {
            var localDotnet = Path.Combine(current.FullName, ".dotnet", "dotnet.exe");
            if (File.Exists(localDotnet))
                return localDotnet;
        }

        string[] commonPaths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet.exe")
        ];

        return commonPaths.FirstOrDefault(File.Exists);
    }

    private static bool HasConfiguredServerUserSecrets()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var secretsPath = Path.Combine(appData, "Microsoft", "UserSecrets", ServerUserSecretsId, "secrets.json");
            if (!File.Exists(secretsPath))
                return false;

            using var doc = JsonDocument.Parse(File.ReadAllText(secretsPath));
            var root = doc.RootElement;

            bool hasConn = root.TryGetProperty("ConnectionStrings:DefaultConnection", out var flatConn)
                && !string.IsNullOrWhiteSpace(flatConn.GetString());
            if (!hasConn && root.TryGetProperty("ConnectionStrings", out var connObj)
                && connObj.ValueKind == JsonValueKind.Object
                && connObj.TryGetProperty("DefaultConnection", out var nestedConn))
            {
                hasConn = !string.IsNullOrWhiteSpace(nestedConn.GetString());
            }

            bool hasJwt = root.TryGetProperty("Jwt:Key", out var flatJwt)
                && Encoding.UTF8.GetByteCount(flatJwt.GetString() ?? string.Empty) >= 32;
            if (!hasJwt && root.TryGetProperty("Jwt", out var jwtObj)
                && jwtObj.ValueKind == JsonValueKind.Object
                && jwtObj.TryGetProperty("Key", out var nestedJwt))
            {
                hasJwt = Encoding.UTF8.GetByteCount(nestedJwt.GetString() ?? string.Empty) >= 32;
            }

            return hasConn && hasJwt;
        }
        catch
        {
            return false;
        }
    }

    private static string LoadOrCreatePersistentJwtKey()
    {
        try
        {
            var path = GetHostConfigFilePath();
            if (File.Exists(path))
            {
                var stored = JsonSerializer.Deserialize<StoredHostConfig>(
                    File.ReadAllText(path),
                    LanDiscoveryProtocol.JsonOptions);
                var existing = WindowsDpapi.UnprotectString(stored?.ProtectedJwtKey);
                if (!string.IsNullOrWhiteSpace(existing) && Encoding.UTF8.GetByteCount(existing) >= 32)
                {
                    return existing;
                }
            }
        }
        catch
        {
            // Fallback sinh khóa mới
        }

        return GenerateJwtKey();
    }

    private static string GenerateJwtKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes);
    }

    private static string GetHostConfigFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VT3CyberZone", "host-config.json");
    }

    public static void MarkConnected(string hostName, string displayLanUrl, bool isLocalHost)
    {
        LastConnectedHostName = hostName;
        LastDisplayLanUrl = displayLanUrl;
        LastConnectedIsLocalHost = isLocalHost;
    }

    private static void RememberConnection(string hostName, string displayLanUrl, bool isLocalHost)
        => MarkConnected(hostName, displayLanUrl, isLocalHost);

    private sealed record StoredHostConfig(
        string MySqlHost,
        int MySqlPort,
        string MySqlDatabase,
        string MySqlUser,
        string ProtectedMySqlPassword,
        string ProtectedJwtKey,
        int ServerPort);

    /// <summary>
    /// Mã hóa cục bộ bằng Windows DPAPI (crypt32.dll) không cần gói NuGet ngoài.
    /// </summary>
    private static class WindowsDpapi
    {
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int CbData;
            public nint PbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            nint pOptionalEntropy,
            nint pvReserved,
            nint pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            nint ppszDataDescr,
            nint pOptionalEntropy,
            nint pvReserved,
            nint pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint LocalFree(nint hMem);

        private const string EmptySentinel = "__EMPTY__";

        public static string ProtectString(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return EmptySentinel;

            var inputBytes = Encoding.UTF8.GetBytes(plainText);
            var inBlob = new DataBlob
            {
                CbData = inputBytes.Length,
                PbData = Marshal.AllocHGlobal(inputBytes.Length)
            };

            try
            {
                Marshal.Copy(inputBytes, 0, inBlob.PbData, inputBytes.Length);
                if (!CryptProtectData(ref inBlob, "VT3CyberZone", 0, 0, 0, CryptProtectUiForbidden, out var outBlob))
                {
                    throw new InvalidOperationException("Không thể mã hóa cấu hình bằng Windows DPAPI.");
                }

                try
                {
                    var outputBytes = new byte[outBlob.CbData];
                    Marshal.Copy(outBlob.PbData, outputBytes, 0, outBlob.CbData);
                    return Convert.ToBase64String(outputBytes);
                }
                finally
                {
                    if (outBlob.PbData != 0)
                        LocalFree(outBlob.PbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inBlob.PbData);
            }
        }

        public static string? UnprotectString(string? protectedBase64)
        {
            if (string.Equals(protectedBase64, EmptySentinel, StringComparison.Ordinal))
                return string.Empty;

            if (string.IsNullOrWhiteSpace(protectedBase64))
                return null;

            byte[] inputBytes;
            try
            {
                inputBytes = Convert.FromBase64String(protectedBase64);
            }
            catch
            {
                return null;
            }

            var inBlob = new DataBlob
            {
                CbData = inputBytes.Length,
                PbData = Marshal.AllocHGlobal(inputBytes.Length)
            };

            try
            {
                Marshal.Copy(inputBytes, 0, inBlob.PbData, inputBytes.Length);
                if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, CryptProtectUiForbidden, out var outBlob))
                {
                    return null;
                }

                try
                {
                    var outputBytes = new byte[outBlob.CbData];
                    Marshal.Copy(outBlob.PbData, outputBytes, 0, outBlob.CbData);
                    return Encoding.UTF8.GetString(outputBytes);
                }
                finally
                {
                    if (outBlob.PbData != 0)
                        LocalFree(outBlob.PbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inBlob.PbData);
            }
        }
    }
}
