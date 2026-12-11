using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIControlTower.Services;

public sealed record MultiplayerOperatorConnection(string Host, string Script, string Socket)
{
    public bool IsValid => ValidHost(Host) && ValidPath(Script) && ValidPath(Socket)
        && Script.EndsWith("/operator_admin.py", StringComparison.Ordinal)
        && Socket.EndsWith("/operator.sock", StringComparison.Ordinal);

    private static bool ValidHost(string? value) => value is { Length: > 0 and <= 200 }
        && Regex.IsMatch(value, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]*(?:@[A-Za-z0-9_][A-Za-z0-9_.-]*)?\z");

    private static bool ValidPath(string? value) => value is { Length: > 1 and <= 512 }
        && Regex.IsMatch(value, @"\A/(?:[A-Za-z0-9_.-]+/)*[A-Za-z0-9_.-]+\z")
        && !value.Split('/').Any(p => p is "." or "..");

    private static string ConfigPath => Path.Combine(ControlTowerSettings.DataDirectory, "phonelol-operator.json");

    public static MultiplayerOperatorConnection? Load()
    {
        try
        {
            var file = new FileInfo(ConfigPath);
            if (!file.Exists || file.Length > 4096 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            var value = JsonSerializer.Deserialize<MultiplayerOperatorConnection>(File.ReadAllText(ConfigPath));
            return value?.IsValid == true ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return null; }
    }

    // Store only destination alias and file paths, never passwords, keys or tokens.
    public void Save()
    {
        if (!IsValid) throw new InvalidDataException("operator connection");
        Directory.CreateDirectory(ControlTowerSettings.DataDirectory);
        if (File.Exists(ConfigPath) && (File.GetAttributes(ConfigPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("linked settings");
        var temporary = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, this);
            File.Move(temporary, ConfigPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed record MultiplayerOperatorRoom(int RoomId, string GameId, string Mode, string Phase,
    int? Elapsed, string Members, int Players, int Spectators, bool CanAbort)
{
    public string ModeLabel => new MultiplayerPlayer("", "", Mode + "_playing", null).StatusLabel.Split('·')[0].Trim();
    public string PhaseLabel => Phase switch { "playing" => "진행 중", "waiting" => "대기 중", "settled" => "결과 처리 완료", _ => "미확인" };
    public string ElapsedLabel => Elapsed is int seconds ? TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "—";
    public string CountLabel => $"{Players}명 / 관전 {Spectators}명";
}

public sealed record MultiplayerOperatorSnapshot(DateTimeOffset ObservedAt,
    IReadOnlyList<MultiplayerPlayer> Players, IReadOnlyList<MultiplayerOperatorRoom> Rooms);

public sealed class MultiplayerOperatorException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed class MultiplayerOperatorClient
{
    private const int Limit = 256 * 1024;
    public async Task<MultiplayerOperatorSnapshot> SnapshotAsync(MultiplayerOperatorConnection connection, CancellationToken ct)
    {
        using var result = await RequestAsync(connection, new { op = "snapshot" }, ct);
        return ParseSnapshot(result.RootElement);
    }

    public async Task<int> AbortAsync(MultiplayerOperatorConnection connection, MultiplayerOperatorRoom room, CancellationToken ct)
    {
        if (!room.CanAbort || room.Phase != "playing" || room.RoomId <= 0 || !ValidGameId(room.GameId))
            throw new MultiplayerOperatorException("not_abortable");
        using var result = await RequestAsync(connection,
            new { op = "abort", roomId = room.RoomId, gameId = room.GameId }, ct);
        var value = result.RootElement;
        if (value.GetProperty("schemaVersion").GetInt32() != 1 ||
            value.GetProperty("roomId").GetInt32() != room.RoomId ||
            value.GetProperty("gameId").GetString() != room.GameId ||
            value.GetProperty("verifiedRemoved").ValueKind != JsonValueKind.True)
            throw new MultiplayerOperatorException("operation_uncertain");
        return Positive(value.GetProperty("released").GetInt32(), 256);
    }

    internal static MultiplayerOperatorSnapshot ParseSnapshot(JsonElement value)
    {
        if (value.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("operator schema");
        var time = DateTimeOffset.Parse(value.GetProperty("observedAt").GetString() ?? "", CultureInfo.InvariantCulture);
        if (DateTimeOffset.UtcNow - time > TimeSpan.FromSeconds(30) || time > DateTimeOffset.UtcNow.AddSeconds(10))
            throw new InvalidDataException("operator stale");
        var players = new List<MultiplayerPlayer>();
        foreach (var p in value.GetProperty("players").EnumerateArray())
        {
            if (players.Count >= 256) throw new InvalidDataException("player count");
            players.Add(new(RequiredText(p, "nickname", 64), RequiredText(p, "guild", 64, true),
                RequiredText(p, "status", 64), Seconds(p)));
        }
        var rooms = new List<MultiplayerOperatorRoom>();
        var ids = new HashSet<int>();
        foreach (var r in value.GetProperty("rooms").EnumerateArray())
        {
            var id = Positive(r.GetProperty("roomId").GetInt32(), int.MaxValue);
            if (!ids.Add(id) || rooms.Count >= 256) throw new InvalidDataException("room count");
            var gameId = RequiredText(r, "gameId", 19);
            var phase = RequiredText(r, "phase", 16);
            if (!ValidGameId(gameId) || phase is not ("playing" or "waiting" or "settled"))
                throw new InvalidDataException("room identity");
            var names = new List<string>();
            var count = 0; var spectators = 0;
            foreach (var m in r.GetProperty("members").EnumerateArray())
            {
                if (names.Count >= 256) throw new InvalidDataException("room members");
                var watching = m.GetProperty("spectator").GetBoolean();
                if (watching) spectators++; else count++;
                var name = RequiredText(m, "nickname", 64);
                names.Add(name + (watching ? " (관전)" : "") +
                    (m.GetProperty("connected").GetBoolean() ? "" : " (연결 끊김)"));
            }
            rooms.Add(new(id, gameId, RequiredText(r, "mode", 32), phase, Seconds(r), string.Join(", ", names),
                count, spectators, phase == "playing" && names.Count > 0 && r.GetProperty("canAbort").GetBoolean()));
        }
        return new(time, players.OrderBy(p => p.Nickname, StringComparer.CurrentCulture).ToArray(), rooms);
    }

    private static bool ValidGameId(string? value) => value is not null && Regex.IsMatch(value, @"\A[1-9][0-9]{0,18}\z");
    private static int Positive(int value, int max) => value > 0 && value <= max ? value : throw new InvalidDataException("integer");
    private static int? Seconds(JsonElement value)
    {
        if (value.GetProperty("elapsed").ValueKind == JsonValueKind.Null) return null;
        var seconds = value.GetProperty("elapsed").GetInt32();
        return seconds >= 0 ? seconds : throw new InvalidDataException("elapsed");
    }
    private static string RequiredText(JsonElement obj, string name, int limit, bool empty = false)
    {
        var value = obj.GetProperty(name).GetString() ?? throw new InvalidDataException("text");
        if (value.Length > limit || (!empty && value.Length == 0) || value.Any(char.IsControl))
            throw new InvalidDataException("text");
        return value;
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[4096]; var output = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > Limit) throw new InvalidDataException("operator response limit");
            output.Append(buffer, 0, read);
        }
        return output.ToString();
    }

    private static async Task<JsonDocument> RequestAsync(MultiplayerOperatorConnection connection, object payload, CancellationToken ct)
    {
        if (!connection.IsValid) throw new MultiplayerOperatorException("invalid_connection");
        var ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh)) throw new MultiplayerOperatorException("ssh_missing");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var info = new ProcessStartInfo(ssh)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        // Use the operator's existing OpenSSH config and known_hosts; never
        // disable host verification, prompt for passwords, or interpolate shell syntax.
        foreach (var arg in new[] { "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=5", "-o", "ClearAllForwardings=yes", "-o", "PermitLocalCommand=no",
            "--", connection.Host, "python3 " + connection.Script + " --socket " + connection.Socket })
            info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new MultiplayerOperatorException("ssh_failed");
        try
        {
            var output = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            var error = ReadBoundedAsync(process.StandardError, timeout.Token);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload).AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            JsonDocument response;
            try { response = JsonDocument.Parse(text); }
            catch (JsonException) { throw new MultiplayerOperatorException("connection_or_request_failed"); }
            try
            {
                if (!response.RootElement.GetProperty("ok").GetBoolean())
                {
                    var code = response.RootElement.TryGetProperty("error", out var field) ? field.GetString() : null;
                    throw new MultiplayerOperatorException(code is "busy" or "stale_room" or "not_abortable" or
                        "membership_changed" or "operation_uncertain" or "connection_or_request_failed" ? code : "server_error");
                }
                if (process.ExitCode != 0) throw new MultiplayerOperatorException("operation_uncertain");
                return response;
            }
            catch { response.Dispose(); throw; }
        }
        finally
        {
            // Only the SSH client process started by this operation; never the
            // running game or any existing SSH connection.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
