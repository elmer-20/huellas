using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdmisionBiometrica.Services;

namespace AdmisionBiometrica.RedLocal;

internal sealed record LocalLanReport(string EquipoId, string Usuario, string Equipo, string Proceso,
    int IngresosPuerta, int IngresosBiometricos, int RegistrosDuplicados, string AdaptadorWifi,
    string SenalWifi, string EstadoWifi, DateTimeOffset Actualizado);
internal sealed record LocalLanNode(string EquipoId, string Usuario, string Equipo, string Direccion,
    int Puerto, int ProcesoId, int Clientes, bool Central, double? RetardoMs, DateTimeOffset Detectado);
internal sealed record LocalLanClient(string EquipoId, string Usuario, string Equipo, DateTimeOffset UltimoContacto);

internal sealed class LocalLanService : IDisposable
{
    private const int ServicePort = 47841;
    private const int DiscoveryPort = 47842;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ExamTransferPackage _package;
    private readonly string _deviceId;
    private readonly string _user;
    private readonly string _computer;
    private readonly bool _admin;
    private readonly byte[] _key;
    private readonly string _groupId;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, LocalLanNode> _nodes = new();
    private readonly ConcurrentDictionary<string, LocalLanClient> _clients = new();
    private readonly ConcurrentDictionary<string, LocalLanReport> _reports = new();
    private UdpClient? _discovery;
    private TcpListener? _listener;
    private Task? _serverReportTask;
    private string? _connectedAddress;
    private string? _preferredAddress;
    private int _preferredPort = ServicePort;
    private Task? _heartbeat;
    private bool _shareAdminReports;
    private bool _central;
    private WifiInfo _wifi = new("No detectado", "", "Servicio Wi-Fi no consultado");

    internal event Action? Changed;
    internal IReadOnlyList<LocalLanNode> Nodes => _nodes.Values.OrderByDescending(n => n.Detectado).ToArray();
    internal IReadOnlyList<LocalLanClient> Clients => ActiveClients();
    internal IReadOnlyList<LocalLanReport> Reports => _reports.Values.OrderBy(r => r.Equipo, StringComparer.CurrentCultureIgnoreCase).ToArray();
    internal bool IsServer => _listener is not null;
    internal bool IsCentral => _central;
    internal string? ConnectedAddress => _connectedAddress;
    internal string DeviceId => _deviceId;
    internal string WifiState => $"{_wifi.Adaptador} · {_wifi.Estado} · señal {_wifi.Senal}";

    internal LocalLanService(ExamTransferPackage package, bool admin)
    {
        _package = package;
        _user = string.IsNullOrWhiteSpace(App.UserName) ? "usuario-local" : App.UserName.Trim();
        _computer = Environment.MachineName;
        _admin = admin;
        _deviceId = LoadDeviceId();
        _key = package.LanGroupKey;
        _groupId = package.LanGroupId;
        LoadReports();
        _ = ListenDiscoveryAsync(_stop.Token);
        _ = MonitorWifiAsync(_stop.Token);
        _ = ProbeNodesAsync(_stop.Token);
    }

    internal void StartServer(bool central)
    {
        if (!_admin) throw new InvalidOperationException("Solo un administrador local puede iniciar un nodo servidor.");
        if (_listener is null)
        {
            var listener = new TcpListener(IPAddress.Any, ServicePort);
            listener.Start(32);
            _listener = listener;
            _ = AcceptClientsAsync(listener, _stop.Token);
        }
        _central = central;
        MergeReport(CurrentReport());
        _ = AnnounceAsync(_stop.Token);
        if (_serverReportTask is null || _serverReportTask.IsCompleted)
            _serverReportTask = RefreshServerReportAsync(_stop.Token);
        Changed?.Invoke();
    }

    internal void StopServer()
    {
        _listener?.Stop();
        _listener = null;
        _central = false;
        Changed?.Invoke();
    }

    internal void SetCentral(bool central)
    {
        if (!_admin) throw new InvalidOperationException("Solo un administrador local puede centralizar los reportes.");
        _central = central;
        if (central && _listener is null) StartServer(true);
        Changed?.Invoke();
    }

    internal async Task ConnectAsync(string address, int port = ServicePort, bool shareAdminReports = false,
        CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(address.Trim(), out var ip) || port is < 1 or > 65535)
            throw new InvalidOperationException("Escribe la dirección IP del administrador en la misma red local.");
        var outgoing = SignMessage(new WireMessage
        {
            Kind = shareAdminReports && _admin ? "admin-merge" : "report",
            ProcessId = _package.Info.ProcesoId, GroupId = _groupId,
            DeviceId = _deviceId, User = _user, Computer = _computer, IsAdmin = _admin,
            Report = CurrentReport(), Reports = shareAdminReports && _admin ? Reports.ToList() : null,
            Central = _central
        });
        var reply = await SendAsync(outgoing, ip.ToString(), port, cancellationToken);
        if (reply.Kind != "status") throw new InvalidOperationException(reply.Message ?? "El nodo no aceptó la conexión.");
        _connectedAddress = $"{ip}:{port}";
        _preferredAddress = ip.ToString();
        _preferredPort = port;
        _shareAdminReports = shareAdminReports && _admin;
        ApplyStatus(reply);
        _heartbeat ??= HeartbeatAsync(_stop.Token);
        Changed?.Invoke();
    }

    internal async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedAddress is null) return;
        var parts = _connectedAddress.Split(':');
        await ConnectAsync(parts[0], int.Parse(parts[1]), _admin, cancellationToken);
    }

    internal async Task ConnectBestAsync(CancellationToken cancellationToken = default)
    {
        var candidates = Nodes.Where(n => n.EquipoId != _deviceId && n.ProcesoId == _package.Info.ProcesoId)
            .OrderByDescending(n => _admin && n.Central).ThenBy(n => n.RetardoMs ?? double.MaxValue).ThenBy(n => n.Clientes)
            .ThenBy(n => n.Direccion, StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("No se detectan administradores en esta LAN. Revisa que estén en la misma Wi-Fi y tengan iniciado el servidor local.");
        Exception? last = null;
        foreach (var node in candidates)
        {
            try
            {
                await ConnectAsync(node.Direccion, node.Puerto, _admin && node.Central, cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or InvalidOperationException or OperationCanceledException)
            { last = ex; }
        }
        throw new InvalidOperationException("No se pudo conectar con los nodos detectados.", last);
    }

    private async Task ListenDiscoveryAsync(CancellationToken token)
    {
        try
        {
            _discovery = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            _discovery.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _discovery.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            while (!token.IsCancellationRequested)
            {
                var packet = await _discovery.ReceiveAsync(token);
                var beacon = JsonSerializer.Deserialize<Beacon>(packet.Buffer, Json);
                if (beacon is null || beacon.GroupId != _groupId ||
                    beacon.ProcessId != _package.Info.ProcesoId || beacon.DeviceId == _deviceId) continue;
                var detected = new LocalLanNode(beacon.DeviceId, beacon.User, beacon.Computer,
                    packet.RemoteEndPoint.Address.ToString(), beacon.Port, beacon.ProcessId, beacon.Clients,
                    beacon.Central, null, DateTimeOffset.UtcNow);
                _nodes.AddOrUpdate(beacon.DeviceId, detected, (_, previous) => detected with
                    { RetardoMs = previous.RetardoMs });
                PruneNodes();
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task AnnounceAsync(CancellationToken token)
    {
        using var sender = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        while (!token.IsCancellationRequested && IsServer)
        {
            try
            {
                var beacon = new Beacon(_groupId, _package.Info.ProcesoId, _deviceId,
                    _user, _computer, ServicePort, ActiveClients().Count, _central);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(beacon, Json);
                await sender.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), token);
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { await Task.Delay(2000, token); }
        }
    }

    private async Task AcceptClientsAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            _ = HandleClientAsync(client, token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(readTimeout.Token);
                if (line is null || line.Length > 2_000_000) return;
                var message = JsonSerializer.Deserialize<WireMessage>(line, Json);
                if (message is null || message.ProcessId != _package.Info.ProcesoId ||
                    message.GroupId != _groupId || !HasValidSignature(message) ||
                    message.DeviceId is not { Length: > 0 and <= 80 } ||
                    message.User is not { Length: > 0 and <= 160 } || message.Computer is not { Length: > 0 and <= 160 })
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new WireMessage { Kind = "error", Message = "Paquete o clave local no coinciden." }, Json));
                    return;
                }
                var now = DateTimeOffset.UtcNow;
                if (message.Kind != "probe")
                    _clients[message.DeviceId ?? ""] = new LocalLanClient(message.DeviceId ?? "", message.User ?? "usuario",
                        message.Computer ?? "equipo", now);
                if (message.Report is { } report && IsValidReport(report)) MergeReport(report);
                if (message.Kind == "admin-merge" && message.IsAdmin && message.Reports is { Count: <= 5000 } reports)
                    foreach (var item in reports.Where(IsValidReport)) MergeReport(item);
                PruneClients();
                SaveReports();
                var response = SignMessage(new WireMessage { Kind = "status", ProcessId = _package.Info.ProcesoId,
                    GroupId = _groupId, Reports = message.IsAdmin ? Reports.ToList() : null,
                    Clients = message.IsAdmin ? ActiveClients() : null, Central = _central });
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json));
                Changed?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
        }
    }

    private async Task<WireMessage> SendAsync(WireMessage message, string address, int port, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var client = new TcpClient();
        await client.ConnectAsync(address, port, timeout.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(message, Json).AsMemory(), timeout.Token);
        string? line = await reader.ReadLineAsync(timeout.Token);
        if (line is null || line.Length > 2_000_000) throw new IOException("El servidor cerró la conexión sin responder.");
        var response = JsonSerializer.Deserialize<WireMessage>(line, Json) ?? throw new IOException("Respuesta local no válida.");
        if (!HasValidSignature(response)) throw new IOException("La firma del servidor local no es válida.");
        return response;
    }

    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(token)) return;
                if (_preferredAddress is { } address)
                    await ConnectAsync(address, _preferredPort, _shareAdminReports, token);
                else
                    await ConnectBestAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException)
            {
                _connectedAddress = null;
                _preferredAddress = null;
                Changed?.Invoke();
            }
            catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or InvalidOperationException)
            {
                _connectedAddress = null;
                _preferredAddress = null;
                Changed?.Invoke();
            }
        }
    }

    private async Task RefreshServerReportAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (IsServer && !token.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(token)) return;
                MergeReport(CurrentReport());
                SaveReports();
                Changed?.Invoke();
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ProbeNodesAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(12));
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(token)) return;
                PruneNodes();
                foreach (var node in Nodes)
                {
                    if (node.EquipoId == _deviceId) continue;
                    var probe = SignMessage(new WireMessage { Kind = "probe", ProcessId = _package.Info.ProcesoId,
                        GroupId = _groupId, DeviceId = _deviceId, User = _user,
                        Computer = _computer, IsAdmin = _admin });
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var reply = await SendAsync(probe, node.Direccion, node.Puerto, token);
                        if (reply.Kind == "status")
                            _nodes.AddOrUpdate(node.EquipoId, node with { RetardoMs = watch.Elapsed.TotalMilliseconds },
                                (_, current) => current with { RetardoMs = watch.Elapsed.TotalMilliseconds });
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or OperationCanceledException)
                    {
                    }
                }
                Changed?.Invoke();
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private void ApplyStatus(WireMessage status)
    {
        if (_admin && status.Reports is { Count: <= 5000 })
            foreach (var report in status.Reports.Where(IsValidReport)) MergeReport(report);
        if (_admin && status.Clients is { Count: <= 5000 })
        {
            _clients.Clear();
            foreach (var client in status.Clients) _clients[client.EquipoId] = client;
        }
        SaveReports();
    }

    private LocalLanReport CurrentReport() => new(_deviceId, _user, _computer, _package.Info.Proceso,
        _package.DoorAttendanceCount, _package.BiometricAttendanceCount, _package.DuplicateAttendanceCount,
        _wifi.Adaptador, _wifi.Senal, _wifi.Estado, DateTimeOffset.UtcNow);

    private bool IsValidReport(LocalLanReport report) => !string.IsNullOrEmpty(report.EquipoId) && report.EquipoId.Length <= 80 &&
        report.Usuario is { Length: <= 160 } && report.Equipo is { Length: <= 160 } && report.Proceso == _package.Info.Proceso &&
        report.AdaptadorWifi is { Length: <= 250 } && report.SenalWifi is { Length: <= 80 } && report.EstadoWifi is { Length: <= 120 } &&
        report.IngresosPuerta >= 0 && report.IngresosBiometricos >= 0 && report.RegistrosDuplicados >= 0;

    private async Task MonitorWifiAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                _wifi = await Task.Run(ReadWifiInfo, token);
                Changed?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private static WifiInfo ReadWifiInfo()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh.exe", "wlan show interfaces")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) return new WifiInfo("No detectado", "", "No se pudo consultar Windows");
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(4000)) { process.Kill(true); return new WifiInfo("No detectado", "", "Consulta agotó el tiempo"); }
            string adapter = "No detectado", signal = "Sin conexión Wi-Fi", state = "Wi-Fi desconectado";
            foreach (string line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] part = line.Split(':', 2);
                if (part.Length != 2) continue;
                string label = part[0].Trim().ToLowerInvariant();
                string value = part[1].Trim();
                if (label.Contains("description") || label.Contains("descripci")) adapter = value;
                else if (label.Contains("signal") || label.Contains("señal")) signal = value;
                else if (label == "state" || label == "estado") state = value;
            }
            if (output.Contains("no se está ejecutando", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("is not running", StringComparison.OrdinalIgnoreCase))
                state = "Servicio Wi-Fi detenido";
            return new WifiInfo(adapter, signal, state);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return new WifiInfo("No detectado", "", "Wi-Fi no disponible: " + ex.Message); }
    }

    private void MergeReport(LocalLanReport report) => _reports[report.EquipoId] = report;

    private List<LocalLanClient> ActiveClients()
    {
        PruneClients();
        return _clients.Values.OrderBy(c => c.Usuario, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void PruneClients()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-30);
        foreach (var row in _clients.Where(kv => kv.Value.UltimoContacto < cutoff)) _clients.TryRemove(row.Key, out _);
    }

    private void PruneNodes()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-10);
        foreach (var row in _nodes.Where(kv => kv.Value.Detectado < cutoff)) _nodes.TryRemove(row.Key, out _);
    }

    private WireMessage SignMessage(WireMessage message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message with { Token = null }, Json);
        return message with { Token = Convert.ToHexString(HMACSHA256.HashData(_key, bytes)) };
    }

    private bool HasValidSignature(WireMessage message)
    {
        string expected = SignMessage(message with { Token = null }).Token ?? "";
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(message.Token ?? ""));
    }

    private string DataPath => Path.Combine(ExamTransferPackage.LocalStorage, "red-local",
        _groupId + "-" + _package.Info.ProcesoId + ".dat");

    private void LoadReports()
    {
        try
        {
            if (!File.Exists(DataPath)) return;
            var data = File.ReadAllBytes(DataPath);
            if (data.Length < 28) return;
            using var aes = new AesGcm(_key, 16);
            byte[] plain = new byte[data.Length - 28];
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
            var rows = JsonSerializer.Deserialize<List<LocalLanReport>>(plain, Json) ?? new();
            foreach (var report in rows.Where(IsValidReport)) MergeReport(report);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException) { }
    }

    private void SaveReports()
    {
        try
        {
            string directory = Path.GetDirectoryName(DataPath)!;
            Directory.CreateDirectory(directory);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(Reports, Json);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[16];
            using (var aes = new AesGcm(_key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
            string temp = DataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, [.. nonce, .. tag, .. cipher]);
            File.Move(temp, DataPath, true);
        }
        catch (IOException) { }
    }

    private static string LoadDeviceId()
    {
        string directory = Path.Combine(ExamTransferPackage.LocalStorage, "red-local");
        string path = Path.Combine(directory, "equipo.id");
        Directory.CreateDirectory(directory);
        if (File.Exists(path) && Guid.TryParse(File.ReadAllText(path).Trim(), out var existing)) return existing.ToString("N");
        string id = Guid.NewGuid().ToString("N");
        File.WriteAllText(path, id, Encoding.ASCII);
        return id;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Stop();
        _discovery?.Dispose();
        _stop.Dispose();
    }

    private sealed record Beacon(string GroupId, int ProcessId, string DeviceId, string User,
        string Computer, int Port, int Clients, bool Central);
    private sealed record WifiInfo(string Adaptador, string Senal, string Estado);

    private sealed record WireMessage
    {
        public string Kind { get; init; } = "";
        public string? Token { get; init; }
        public int ProcessId { get; init; }
        public string GroupId { get; init; } = "";
        public string? DeviceId { get; init; }
        public string? User { get; init; }
        public string? Computer { get; init; }
        public bool IsAdmin { get; init; }
        public bool Central { get; init; }
        public string? Message { get; init; }
        public LocalLanReport? Report { get; init; }
        public List<LocalLanReport>? Reports { get; init; }
        public List<LocalLanClient>? Clients { get; init; }
    }
}
