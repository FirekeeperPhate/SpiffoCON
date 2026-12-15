using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Renci.SshNet.Common;
using SpiffoCON.Core.Files;

namespace SpiffoCON.Core.Bridge;

/// <summary>
/// Where the bridge mod reads requests and writes replies: the server's Zomboid/Lua folder up to game 42.22;
/// from 42.23 a mod writes only in Zomboid/mod_storage/spiffoconbridge, and reads there first, then in Zomboid/Lua.
/// </summary>
public interface IBridgeFiles : IDisposable
{
    string Description { get; }

    /// <summary>The file's text, or null if it doesn't exist.</summary>
    Task<string?> ReadAsync(string name, CancellationToken ct = default);

    /// <summary>Replaces the file in one step, so the bridge never reads half a request.</summary>
    Task WriteAsync(string name, string text, CancellationToken ct = default);
}

/// <summary>The two places of the bridge's files: Zomboid/Lua (game up to 42.22) and Zomboid/mod_storage/spiffoconbridge (42.23 on).</summary>
public static class BridgeFolders
{
    /// <summary>The mod storage folder's name: the mod id in lower case, as the game makes it.</summary>
    public const string StorageName = "spiffoconbridge";
    public const string StorageParent = "mod_storage";

    /// <summary>
    /// From the folder known (normally Zomboid/Lua; the storage folder itself is accepted too) the Lua folder and
    /// the storage folder, with the separator given ('/' over SFTP).
    /// </summary>
    public static (string Lua, string Storage) Of(string folder, char separator)
    {
        var trimmed = folder.TrimEnd('/', '\\');
        var parts = trimmed.Split('/', '\\');
        string Parent(string path, int levels)
        {
            var p = path;
            for (int i = 0; i < levels; i++)
            {
                int cut = p.LastIndexOfAny(['/', '\\']);
                p = cut <= 0 ? (cut == 0 ? p[..1] : "") : p[..cut];
            }
            return p;
        }
        string Join(string parent, params string[] names) =>
            (parent.Length == 0 ? "" : parent.TrimEnd('/', '\\') + separator) + string.Join(separator, names);
        if (parts.Length >= 2
            && parts[^1].Equals(StorageName, StringComparison.OrdinalIgnoreCase)
            && parts[^2].Equals(StorageParent, StringComparison.OrdinalIgnoreCase))
            return (Join(Parent(trimmed, 2), "Lua"), trimmed);
        return (trimmed, Join(Parent(trimmed, 1), StorageParent, StorageName));
    }
}

public sealed class LocalBridgeFiles : IBridgeFiles
{
    readonly string _lua;
    readonly string _storage;

    public LocalBridgeFiles(string folder) => (_lua, _storage) = BridgeFolders.Of(folder, Path.DirectorySeparatorChar);

    public string Description => "Folder: " + (Directory.Exists(_storage) ? _storage : _lua);

    public async Task<string?> ReadAsync(string name, CancellationToken ct = default)
    {
        // the newer of the two: the storage one on a 42.23 server, the Lua one on an older server
        string? path = null;
        var time = DateTime.MinValue;
        foreach (var folder in new[] { _storage, _lua })
        {
            var candidate = Path.Combine(folder, name);
            if (File.Exists(candidate) && (path is null || File.GetLastWriteTimeUtc(candidate) > time))
                (path, time) = (candidate, File.GetLastWriteTimeUtc(candidate));
        }
        if (path is null)
            return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string name, string text, CancellationToken ct = default)
    {
        // a 42.23 game reads the storage one first; the Lua one is still written, for a server back on an older game
        if (Directory.Exists(_storage))
        {
            await WriteInAsync(_storage, name, text, ct).ConfigureAwait(false);
            if (Directory.Exists(_lua))
            {
                try { await WriteInAsync(_lua, name, text, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return;
        }
        await WriteInAsync(_lua, name, text, ct).ConfigureAwait(false);
    }

    static async Task WriteInAsync(string folder, string name, string text, CancellationToken ct)
    {
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path + ".tmp", text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        // the game (a local server) may be reading the file this very moment: Windows then refuses
        // the replace for a few milliseconds
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(path + ".tmp", path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose() { }
}

public sealed class SftpBridgeFiles : IBridgeFiles
{
    Renci.SshNet.SftpClient? _client;
    SftpSettings _settings;
    bool _disposed;
    readonly string _lua;
    readonly string _storage;
    // the storage folder, once seen, stays: the game makes it and never removes it
    bool _storageSeen;

    public SftpBridgeFiles(SftpSettings settings, string remoteFolder)
    {
        _settings = settings;
        (_lua, _storage) = BridgeFolders.Of(remoteFolder, '/');
    }

    public string Description => $"SFTP {_settings.Host}: {(_storageSeen ? _storage : _lua)}";

    static string Remote(string folder, string name) => folder.TrimEnd('/') + "/" + name;

    async Task<Renci.SshNet.SftpClient> ClientAsync(CancellationToken ct)
    {
        if (_client is { IsConnected: true })
            return _client;
        // forget the old client before reconnecting: if this attempt fails, the next one must
        // not find a disposed client (IsConnected throws then) and never try again
        _client?.Dispose();
        _client = null;
        var (client, fingerprint) = await SftpProbe.ConnectAsync(_settings, ct).ConfigureAwait(false);
        if (_disposed)
        {
            // closed while connecting: this session must not stay open
            client.Dispose();
            throw new ObjectDisposedException(GetType().Name);
        }
        // reconnections insist on the key seen now
        _settings = _settings.Pinned(fingerprint);
        _client = client;
        return client;
    }

    async Task<bool> StorageExistsAsync(Renci.SshNet.SftpClient client, CancellationToken ct)
    {
        if (!_storageSeen)
            _storageSeen = await client.ExistsAsync(_storage, ct).ConfigureAwait(false);
        return _storageSeen;
    }

    public async Task<string?> ReadAsync(string name, CancellationToken ct = default)
    {
        var client = await ClientAsync(ct).ConfigureAwait(false);
        // the newer of the two: the storage one on a 42.23 server, the Lua one on an older server
        string? path = null;
        var time = DateTime.MinValue;
        string[] folders = await StorageExistsAsync(client, ct).ConfigureAwait(false) ? [_storage, _lua] : [_lua];
        foreach (var folder in folders)
        {
            try
            {
                var attributes = await client.GetAttributesAsync(Remote(folder, name), ct).ConfigureAwait(false);
                if (path is null || attributes.LastWriteTimeUtc > time)
                    (path, time) = (Remote(folder, name), attributes.LastWriteTimeUtc);
            }
            catch (SftpPathNotFoundException)
            {
            }
        }
        if (path is null)
            return null;
        try
        {
            using var buffer = new MemoryStream();
            await client.DownloadFileAsync(path, buffer, ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string name, string text, CancellationToken ct = default)
    {
        var client = await ClientAsync(ct).ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(text);
        // a 42.23 game reads the storage one first; the Lua one is still written, for a server back on an older game
        if (await StorageExistsAsync(client, ct).ConfigureAwait(false))
        {
            await WriteInAsync(client, _storage, name, bytes, ct).ConfigureAwait(false);
            try { await WriteInAsync(client, _lua, name, bytes, ct).ConfigureAwait(false); }
            catch (SshException) { }
            return;
        }
        await WriteInAsync(client, _lua, name, bytes, ct).ConfigureAwait(false);
    }

    static async Task WriteInAsync(Renci.SshNet.SftpClient client, string folder, string name, byte[] bytes, CancellationToken ct)
    {
        var target = Remote(folder, name);
        var temp = target + ".tmp";
        using (var upload = new MemoryStream(bytes))
            await client.UploadFileAsync(upload, temp, ct).ConfigureAwait(false);
        try
        {
            client.RenameFile(temp, target, isPosix: true);
        }
        catch (Exception ex) when (ex is SshException or NotSupportedException)
        {
            // no posix-rename: a request file is small and rewritten every time, so an in-place
            // upload is acceptable here (the SEQ/END framing rejects a half-read one)
            using (var upload = new MemoryStream(bytes))
                await client.UploadFileAsync(upload, target, ct).ConfigureAwait(false);
            try { await client.DeleteFileAsync(temp, ct).ConfigureAwait(false); } catch (SshException) { }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _client?.Dispose();
    }
}

public sealed class BridgeException(string message) : Exception(message);

public sealed record BridgeReply(string Id, bool Ok, JsonElement Data, string? Error);

/// <summary>
/// Talks to the SpiffoCON Bridge mod (bridge/SpiffoCONBridge) through two files:
/// spiffocon_in.txt ("SEQ n" + one request per line: id TAB action TAB args) and
/// spiffocon_out.txt ("SEQ n", one JSON reply per line, "END n"). Sequence numbers are
/// millisecond timestamps, so they keep growing across app restarts.
/// </summary>
public sealed partial class BridgeClient(IBridgeFiles files)
{
    public const string InFile = "spiffocon_in.txt";
    public const string OutFile = "spiffocon_out.txt";

    readonly SemaphoreSlim _gate = new(1, 1);
    long _lastSeq;

    public IBridgeFiles Files { get; } = files;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(700);

    public async Task<IReadOnlyList<BridgeReply>> SendAsync(IReadOnlyList<(string Action, string[] Args)> requests, CancellationToken ct = default)
    {
        foreach (var (action, args) in requests)
            foreach (var part in args.Prepend(action))
                if (part.Contains('\t') || part.Contains('\n') || part.Contains('\r'))
                    throw new ArgumentException("Bridge request values can't contain tabs or line breaks.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long seq = Math.Max(_lastSeq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _lastSeq = seq;
            var sb = new StringBuilder().Append("SEQ ").Append(seq).Append('\n');
            for (int i = 0; i < requests.Count; i++)
                sb.Append(i + 1).Append('\t').Append(string.Join('\t', requests[i].Args.Prepend(requests[i].Action))).Append('\n');
            // bridge v3 runs a batch only once it sees its END line: never half a request file
            sb.Append("END ").Append(seq).Append('\n');
            await Files.WriteAsync(InFile, sb.ToString(), ct).ConfigureAwait(false);

            var deadline = DateTime.UtcNow + Timeout;
            // the last look is after the deadline, right before giving up: an action the server ran in the
            // last moments is not reported as failed
            for (bool last = false; !last;)
            {
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
                last = DateTime.UtcNow >= deadline;
                var text = await Files.ReadAsync(OutFile, ct).ConfigureAwait(false);
                if (text is not null && TryParse(text, seq, out var replies))
                    return InRequestOrder(replies, requests.Count);
            }
            // an empty batch replaces the unanswered one: a paused server must not run it much later,
            // after the user was told it failed (and maybe tried again)
            try
            {
                long cancel = Math.Max(_lastSeq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _lastSeq = cancel;
                await Files.WriteAsync(InFile, $"SEQ {cancel}\nEND {cancel}\n", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            throw new BridgeException(
                $"No reply from the bridge within {Timeout.TotalSeconds:0} s. Check that the SpiffoCON Bridge mod is in the server's mod list " +
                "(Mods= and WorkshopItems=). The bridge runs only while the server isn't paused: with PauseEmpty=true an empty server is paused.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JsonElement> SendAsync(string action, params string[] args)
    {
        var reply = (await SendAsync([(action, args)]).ConfigureAwait(false))[0];
        if (!reply.Ok)
            throw new BridgeException(reply.Error ?? "The bridge reported an error.");
        return reply.Data;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"""id""\s*:\s*""?([^"",}]+)")]
    private static partial System.Text.RegularExpressions.Regex ReplyId();

    /// <summary>
    /// One reply per request, matched by id: bridge v2 answers the END line of a v3 request file as
    /// an extra (failed) request, which must not count.
    /// </summary>
    static IReadOnlyList<BridgeReply> InRequestOrder(IReadOnlyList<BridgeReply> replies, int count)
    {
        var result = new List<BridgeReply>(count);
        for (int i = 1; i <= count; i++)
        {
            var id = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            result.Add(replies.FirstOrDefault(r => r.Id == id) ?? new BridgeReply(id, false, default, "The bridge sent no reply to this request."));
        }
        return result;
    }

    static bool TryParse(string text, long seq, out IReadOnlyList<BridgeReply> replies)
    {
        replies = [];
        // '\n' only: ReplaceLineEndings would also break a reply at a U+2028 inside a name
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
        if (lines.Length < 2 || lines[0] != $"SEQ {seq}" || lines[^1] != $"END {seq}")
            return false;
        var list = new List<BridgeReply>();
        foreach (var line in lines[1..^1])
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                list.Add(new BridgeReply(
                    root.GetProperty("id").ToString(),
                    root.TryGetProperty("ok", out var ok) && ok.GetBoolean(),
                    root.TryGetProperty("data", out var data) ? data.Clone() : default,
                    root.TryGetProperty("error", out var error) ? error.GetString() : null));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // one unreadable reply (bridge v2 left control characters unescaped) fails only its request
                var id = ReplyId().Match(line) is { Success: true } m ? m.Groups[1].Value : "?";
                list.Add(new BridgeReply(id, false, default, "The bridge sent a reply SpiffoCON could not read: " + ex.Message));
            }
        }
        replies = list;
        return true;
    }

    // ---- typed calls ----

    public async Task<int> PingAsync() => (await SendAsync("ping").ConfigureAwait(false)).GetProperty("version").GetInt32();

    public async Task<IReadOnlyList<BridgePlayer>> PlayersAsync() =>
        Deserialize((await SendAsync("players").ConfigureAwait(false)), BridgeJson.Default.ListBridgePlayer);

    public async Task<IReadOnlyList<BridgeItem>> InventoryAsync(string username) =>
        Deserialize((await SendAsync("inventory", username).ConfigureAwait(false)), BridgeJson.Default.ListBridgeItem);

    public async Task<IReadOnlyList<BridgeVehicle>> VehiclesAsync() =>
        Deserialize((await SendAsync("vehicles").ConfigureAwait(false)), BridgeJson.Default.ListBridgeVehicle);

    public async Task<BridgeWorld> WorldAsync() =>
        (await SendAsync("world").ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeWorld) ?? new BridgeWorld();

    // ---- write actions (bridge v2); the bridge also writes each one to the admin log ----

    /// <summary>Full heal of every body part, synced to the player's client. Returns the new health.</summary>
    public async Task<int?> HealAsync(string username)
    {
        var data = await SendAsync("heal", username).ConfigureAwait(false);
        return data.TryGetProperty("health", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : null;
    }

    /// <summary>
    /// Removes up to <paramref name="count"/> items of a type (0 = all), bags included. Worn clothes
    /// and attached items are left alone: they are counted in SkippedWorn.
    /// </summary>
    /// <param name="container">Only items listed under this container ("Inventory > Backpack"); bridge v3.</param>
    public async Task<(int Removed, int SkippedWorn)> RemoveItemAsync(string username, string fullType, int count, string? container = null)
    {
        var countText = Math.Max(0, count).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var data = await (string.IsNullOrEmpty(container)
            ? SendAsync("removeitem", username, fullType, countText)
            : SendAsync("removeitem", username, fullType, countText, container)).ConfigureAwait(false);
        return (data.GetProperty("removed").GetInt32(), data.TryGetProperty("skippedWorn", out var s) ? s.GetInt32() : 0);
    }

    /// <summary>What <see cref="ItemActionAsync"/> can do to the items of a row.</summary>
    public enum ItemAction
    {
        /// <summary>As new: condition, the head of a tool, the edge of a blade; clothes mended and washed.</summary>
        Repair,

        /// <summary>Blood and dirt off clothes, bags and weapons.</summary>
        Clean,

        /// <summary>Water to the top, where water can go.</summary>
        Fill,
        Empty,

        /// <summary>A battery, a lighter: full again.</summary>
        Recharge,
    }

    /// <summary>
    /// Does something to the items of one type a player has in one container (bridge v14), and tells the
    /// player's game. Returns how many it was done to, and how many it does not apply to.
    /// </summary>
    public async Task<(int Done, int Skipped)> ItemActionAsync(string username, ItemAction action, string fullType, string? container = null)
    {
        var data = await SendAsync("itemaction", username, action.ToString().ToLowerInvariant(), fullType, container ?? "").ConfigureAwait(false);
        return (data.GetProperty("done").GetInt32(), data.TryGetProperty("skipped", out var s) ? s.GetInt32() : 0);
    }

    /// <summary>
    /// What a player holds, wears and has attached, each as new (bridge v15): the Repair of
    /// <see cref="ItemActionAsync"/> on all of it at once.
    /// </summary>
    public async Task<BridgeGearRepair> RepairGearAsync(string username) =>
        (await SendAsync("repairgear", username).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeGearRepair) ?? new BridgeGearRepair();

    /// <summary>
    /// Hunger, thirst, tiredness, exertion, stress, panic, boredom, unhappiness, pain, drunkenness and sickness
    /// of a player back to nothing (bridge v16). Returns how many of the game's stats were reset.
    /// </summary>
    public async Task<(int Restored, bool Cold)> RestoreNeedsAsync(string username)
    {
        var data = await SendAsync("restoreneeds", username).ConfigureAwait(false);
        // a cold is kept by the body, not as a stat: taken away with the rest, and said when there was one
        return (data.GetProperty("restored").GetInt32(), data.TryGetProperty("cold", out var cold) && cold.ValueKind == JsonValueKind.True);
    }

    /// <summary>Every trait of the game, with whether an online player has it (bridge v16).</summary>
    public async Task<IReadOnlyList<BridgeTrait>> TraitsAsync(string username) =>
        Deserialize(await SendAsync("traits", username).ConfigureAwait(false), BridgeJson.Default.ListBridgeTrait);

    /// <summary>
    /// Gives a trait to a player, or takes it away (bridge v16), as the game's own admin window does, and tells
    /// the player's game. Returns the trait's name.
    /// </summary>
    public async Task<string> SetTraitAsync(string username, string traitId, bool add)
    {
        var data = await SendAsync("settrait", username, traitId, add ? "add" : "remove").ConfigureAwait(false);
        return data.TryGetProperty("name", out var name) ? name.GetString() ?? traitId : traitId;
    }

    /// <summary>
    /// Writes a line in the General chat under a name (bridge v17), as an ordinary message: not the alert of
    /// servermsg. The bridge sends it to each player's game, where its own file shows it, and writes it to the
    /// chat log. The reply says the name and the text as they went (the bridge trims and may cut them).
    /// </summary>
    public async Task<BridgeChat> ChatAsync(string author, string text)
    {
        // a request is one line of values apart by tabs
        static string OneLine(string value) => string.Join(' ', value.Split(['\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        string asked = OneLine(text);
        var data = await SendAsync("chat", OneLine(author), asked).ConfigureAwait(false);
        string said = data.TryGetProperty("text", out var t) ? t.GetString() ?? asked : asked;
        return new BridgeChat(
            data.TryGetProperty("author", out var a) ? a.GetString() ?? author : author,
            said,
            data.TryGetProperty("players", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
            said.Length < asked.Length);
    }

    /// <summary>The same line as <see cref="ChatAsync"/>, shown to one player only (bridge v18).</summary>
    public async Task<BridgeChat> TellAsync(string username, string author, string text)
    {
        static string OneLine(string value) => string.Join(' ', value.Split(['\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        string asked = OneLine(text);
        var data = await SendAsync("tell", username, OneLine(author), asked).ConfigureAwait(false);
        string said = data.TryGetProperty("text", out var t) ? t.GetString() ?? asked : asked;
        return new BridgeChat(data.TryGetProperty("author", out var a) ? a.GetString() ?? author : author, said, 1, said.Length < asked.Length);
    }

    // ---- bridge v18: objects of the world, generators, zombies in a box, how the server is doing ----

    /// <summary>
    /// What stands on the squares around a player, on their floor: furniture, walls, doors, lights (bridge v18).
    /// Not the items on the ground; the floor only when asked.
    /// </summary>
    public async Task<BridgeObjects> ObjectsAsync(string username, int radius, bool floors = false) =>
        (await SendAsync("objects", username, Number(radius), floors ? "1" : "0").ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeObjects) ?? new BridgeObjects();

    /// <summary>
    /// Removes an object of the world as the game's own "Destroy tile" does (bridge v18). What it held is left
    /// on the ground. Returns its name and how many items were left there.
    /// </summary>
    public async Task<(string Removed, int Dumped)> RemoveObjectAsync(BridgeObject o)
    {
        var data = await SendAsync("removeobject", Number(o.X), Number(o.Y), Number(o.Z), Number(o.Index), o.Sprite ?? "").ConfigureAwait(false);
        return (data.TryGetProperty("removed", out var name) ? name.GetString() ?? o.Sprite ?? "" : o.Sprite ?? "",
            data.TryGetProperty("dumped", out var dumped) && dumped.ValueKind == JsonValueKind.Number ? dumped.GetInt32() : 0);
    }

    /// <summary>The generators within a radius of each player online (bridge v18).</summary>
    public async Task<BridgeGenerators> GeneratorsAsync(int radius) =>
        (await SendAsync("generators", Number(radius)).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeGenerators) ?? new BridgeGenerators();

    public enum GeneratorAction { Refuel, Repair, On, Off, Connect, Disconnect }

    /// <summary>Does one thing to the generator of a square (bridge v18); returns it as it is after.</summary>
    public async Task<BridgeGenerator> GeneratorAsync(BridgeGenerator g, GeneratorAction action) =>
        (await SendAsync("generator", Number(g.X), Number(g.Y), Number(g.Z), action.ToString().ToLowerInvariant()).ConfigureAwait(false))
            .Deserialize(BridgeJson.Default.BridgeGenerator) ?? g;

    /// <summary>Fuel to the top in every generator within a radius of the players online (bridge v18); returns how many.</summary>
    public async Task<int> RefuelGeneratorsAsync(int radius) =>
        (await SendAsync("refuelgenerators", Number(radius)).ConfigureAwait(false)).GetProperty("filled").GetInt32();

    /// <summary>
    /// How many zombies are in the square of squares x ± radius, y ± radius, floor by floor (bridge v18): the
    /// box RCON's removezombies takes.
    /// </summary>
    public async Task<BridgeZombiesIn> ZombiesInAsync(int x, int y, int radius) =>
        (await SendAsync("zombiesin", Number(x), Number(y), Number(radius)).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeZombiesIn) ?? new BridgeZombiesIn();

    /// <summary>The server's updates of the last minute, second by second, and what it has loaded (bridge v18).</summary>
    public async Task<BridgePerf> PerfAsync() =>
        (await SendAsync("perf").ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgePerf) ?? new BridgePerf();

    static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The animals of the players (not the wild ones) within a radius of each player online (bridge v15).</summary>
    /// <summary>The black box as the bridge left it (bridge v21): read from its file, the server need not be running.</summary>
    public async Task<List<BlackBoxLine>> BlackBoxAsync(CancellationToken ct = default) =>
        await Files.ReadAsync(BlackBox.File, ct).ConfigureAwait(false) is { } text ? BlackBox.Parse(text) : [];

    public async Task<BridgeAnimals> AnimalsAsync(int radius) =>
        (await SendAsync("animals", Number(radius)).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeAnimals) ?? new BridgeAnimals();

    /// <summary>
    /// Hunger and thirst to nothing (bridge v15): for every animal <see cref="AnimalsAsync"/> lists, or for the
    /// one with that id. Returns how many.
    /// </summary>
    public async Task<int> FeedAnimalsAsync(int radius, int? id = null)
    {
        var data = await (id is { } one
            ? SendAsync("feedanimals", Number(radius), Number(one))
            : SendAsync("feedanimals", Number(radius))).ConfigureAwait(false);
        return data.GetProperty("fed").GetInt32();
    }

    /// <summary>
    /// Water to the top in the feeding troughs within a radius of each player online (bridge v15). One with
    /// feed in it holds no water and is left; returns those filled, those with feed, and those full already.
    /// </summary>
    public async Task<(int Filled, int WithFeed, int Full)> FillTroughsAsync(int radius)
    {
        var data = await SendAsync("filltroughs", Number(radius)).ConfigureAwait(false);
        return (data.GetProperty("filled").GetInt32(), data.GetProperty("withFeed").GetInt32(), data.GetProperty("full").GetInt32());
    }

    // the script name makes bridge v3 refuse another vehicle that got the same runtime id meanwhile
    /// <summary>
    /// Repairs a vehicle completely. With bridge v13 the parts that were gone (a wheel, a window, the
    /// battery...) are put back too, and the reply names them; an older bridge answers nothing more.
    /// </summary>
    public async Task<BridgeRepair> RepairVehicleAsync(int id, string? script = null) =>
        (await VehicleAsync("repairvehicle", id, script).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeRepair) ?? new BridgeRepair();

    /// <summary>Repairs completely the vehicle an online player is in (bridge v13).</summary>
    public async Task<BridgeRepair> RepairVehicleOfAsync(string username) =>
        (await SendAsync("repairvehicleof", username).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeRepair) ?? new BridgeRepair();

    /// <summary>One vehicle part by part, as the game's mechanics window shows it (bridge v13).</summary>
    public async Task<BridgeVehicleDetails> VehicleDetailsAsync(int id, string? script = null) =>
        (await VehicleAsync("vehicle", id, script).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeVehicleDetails) ?? new BridgeVehicleDetails();

    /// <summary>One part of a vehicle made whole, or put back when it is gone (bridge v13).</summary>
    public async Task<BridgePartRepair> RepairPartAsync(int id, string? script, string partId) =>
        (await SendAsync("repairpart", id.ToString(System.Globalization.CultureInfo.InvariantCulture), script ?? "", partId).ConfigureAwait(false))
            .Deserialize(BridgeJson.Default.BridgePartRepair) ?? new BridgePartRepair();

    public Task RefuelVehicleAsync(int id, string? script = null) => VehicleAsync("refuelvehicle", id, script);

    public Task RemoveVehicleAsync(int id, string? script = null) => VehicleAsync("removevehicle", id, script);

    // ---- corpses (bridge v6) ----

    /// <summary>The bridge clamps the radius to this.</summary>
    public const int MaxCorpseRadius = 100;

    /// <summary>
    /// Removes the zombie corpses (not players' or animals') within a radius of a square, on every floor.
    /// Returns how many, and how many of those squares the server had loaded (none: nobody is near).
    /// </summary>
    public async Task<(int Removed, int LoadedSquares)> RemoveCorpsesAsync(int x, int y, int radius, string? aroundPlayer = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        // with a player, the bridge uses where they are now (x and y are from the last refresh)
        var data = await (aroundPlayer is null
            ? SendAsync("removecorpses", x.ToString(inv), y.ToString(inv), radius.ToString(inv))
            : SendAsync("removecorpses", x.ToString(inv), y.ToString(inv), radius.ToString(inv), aroundPlayer)).ConfigureAwait(false);
        return (data.GetProperty("removed").GetInt32(), data.TryGetProperty("loaded", out var loaded) ? loaded.GetInt32() : 0);
    }

    /// <summary>
    /// The items lying on the ground within a radius (every floor): counted, or with <paramref name="apply"/>
    /// removed. Those inside a safehouse stay, and are counted apart, unless <paramref name="safehouses"/>.
    /// </summary>
    public async Task<BridgeGroundItems> RemoveGroundItemsAsync(int x, int y, int radius, bool apply, bool safehouses, string? aroundPlayer = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var data = await SendAsync("removegrounditems", x.ToString(inv), y.ToString(inv), radius.ToString(inv),
            apply ? "1" : "0", safehouses ? "1" : "0", aroundPlayer ?? "").ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeGroundItems) ?? new BridgeGroundItems();
    }

    /// <summary>
    /// The containers that lost the part that holds liquids (bridge v14): a bucket that shows as a plain
    /// "Bucket" and can't be filled any more. In the inventories of the players online (of one, with
    /// <paramref name="username"/>), on the squares within <paramref name="radius"/> of each, and in the
    /// crates and shelves there. With <paramref name="apply"/> each is replaced by a new, empty one of the same
    /// type in the same place; without, they are only counted.
    /// </summary>
    public async Task<BridgeFluidFix> FixFluidsAsync(bool apply, int radius, string? username = null)
    {
        var data = await SendAsync("fixfluids", apply ? "1" : "0",
            radius.ToString(System.Globalization.CultureInfo.InvariantCulture), username ?? "").ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeFluidFix) ?? new BridgeFluidFix();
    }

    /// <summary>
    /// Bridge v20: switches on or off the bridge's own look for broken containers and built things (every few
    /// minutes with players online, SpiffoCON open or not; kept with the world), or with null only asks.
    /// </summary>
    public async Task<BridgeAutoFix> AutoFixAsync(bool? on)
    {
        var data = await SendAsync("autofix", on switch { true => "on", false => "off", null => "" }).ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeAutoFix) ?? new BridgeAutoFix();
    }

    /// <summary>Puts out the fires within a radius (every floor). Returns the burning squares put out, and the loaded squares.</summary>
    public async Task<(int Stopped, int LoadedSquares)> StopFiresAsync(int x, int y, int radius, string? aroundPlayer = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var data = await SendAsync("stopfires", x.ToString(inv), y.ToString(inv), radius.ToString(inv), aroundPlayer ?? "").ConfigureAwait(false);
        return (data.GetProperty("stopped").GetInt32(), data.TryGetProperty("loaded", out var loaded) ? loaded.GetInt32() : 0);
    }

    // ---- items on the ground and fires above, safehouses, player sheet, time, keys: bridge v7 ----

    public async Task<IReadOnlyList<BridgeSafehouse>> SafehousesAsync() =>
        Deserialize(await SendAsync("safehouses").ConfigureAwait(false), BridgeJson.Default.ListBridgeSafehouse);

    /// <summary>
    /// Removes a safehouse (what is inside stays). The owner is checked by the bridge: ids are given again.
    /// False when the server could only take it off its own list, and clients learn at their next login.
    /// </summary>
    public async Task<bool> RemoveSafehouseAsync(string id, string? owner)
    {
        var data = await SendAsync("removesafehouse", id, owner ?? "").ConfigureAwait(false);
        return !data.TryGetProperty("synced", out var synced) || synced.GetBoolean();
    }

    /// <summary>Traits, skills and condition of an online player.</summary>
    public async Task<BridgePlayerDetails> PlayerDetailsAsync(string username) =>
        (await SendAsync("playerdetails", username).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgePlayerDetails) ?? new BridgePlayerDetails();

    /// <summary>
    /// Skips the clock forward to the next time it is that hour (0 up to 24, decimals for minutes): the game
    /// has no way back. Returns the world after it, with <see cref="BridgeWorld.SkippedHours"/>.
    /// </summary>
    public async Task<BridgeWorld> SetTimeAsync(double hour) =>
        (await SendAsync("settime", hour.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false))
            .Deserialize(BridgeJson.Default.BridgeWorld) ?? new BridgeWorld();

    /// <summary>Puts a key of the vehicle in the player's inventory. Returns the key's name.</summary>
    public async Task<string?> GiveVehicleKeyAsync(int id, string? script, string username)
    {
        var data = await SendAsync("vehiclekey", id.ToString(System.Globalization.CultureInfo.InvariantCulture), script ?? "", username).ConfigureAwait(false);
        return data.TryGetProperty("name", out var name) ? name.GetString() : null;
    }

    // ---- items put on the ground (bridge v8) ----

    /// <summary>The bridge puts at most this many objects down in one request.</summary>
    public const int MaxSpawn = 500;

    /// <summary>
    /// Puts items on the floor of a square (it must be loaded: near a player). Types the server does not
    /// know are skipped and named in the reply.
    /// </summary>
    public async Task<BridgeSpawn> SpawnItemsAsync(int x, int y, int z, IReadOnlyList<(string FullType, int Count)> items)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var (fullType, count) in items)
            if (fullType.Length == 0 || fullType.Any(c => c is ',' or '=' || char.IsWhiteSpace(c)) || count < 1)
                throw new ArgumentException($"Not an item to put down: \"{fullType}\" x {count}.");
        var list = string.Join(",", items.Select(i => i.FullType + "=" + i.Count.ToString(inv)));
        var data = await SendAsync("spawnitems", x.ToString(inv), y.ToString(inv), z.ToString(inv), list).ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeSpawn) ?? new BridgeSpawn();
    }

    /// <summary>The most animals the bridge puts down at once (its MAX_ANIMALS).</summary>
    public const int MaxAnimals = 20;

    /// <summary>The kinds of animal the server knows, with their breeds (bridge v22).</summary>
    public async Task<IReadOnlyList<BridgeAnimalKind>> AnimalKindsAsync() =>
        Deserialize(await SendAsync("animalkinds").ConfigureAwait(false), BridgeJson.Default.ListBridgeAnimalKind);

    /// <summary>New animals on a square (bridge v22); it must be loaded, near a player, and free.</summary>
    public async Task<int> SpawnAnimalAsync(string type, string breed, int x, int y, int z, int count)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var data = await SendAsync("spawnanimal", type, breed, x.ToString(inv), y.ToString(inv), z.ToString(inv), count.ToString(inv)).ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeAnimalSpawn)?.Spawned ?? 0;
    }

    /// <summary>The burnt and smashed vehicles within a radius: counted, or with <paramref name="apply"/> removed.</summary>
    public async Task<BridgeWrecks> RemoveWrecksAsync(int x, int y, int radius, bool apply, string? aroundPlayer = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var data = await SendAsync("removewrecks", x.ToString(inv), y.ToString(inv), radius.ToString(inv), apply ? "1" : "0", aroundPlayer ?? "").ConfigureAwait(false);
        return data.Deserialize(BridgeJson.Default.BridgeWrecks) ?? new BridgeWrecks();
    }

    // ---- hair style (bridge v9) ----

    /// <summary>The hair styles an online player can be given (not the variants drawn under hats), and theirs now.</summary>
    public async Task<BridgeHairStyles> HairStylesAsync(string username) =>
        (await SendAsync("hairstyles", username).ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeHairStyles) ?? new BridgeHairStyles();

    /// <summary>
    /// Gives an online player a hair style: on the server's copy of the player, which is the one saved, and
    /// to the players near them. Returns the style they had before.
    /// </summary>
    public async Task<string?> SetHairAsync(string username, string style)
    {
        var data = await SendAsync("sethair", username, style).ConfigureAwait(false);
        return data.TryGetProperty("before", out var before) && before.ValueKind == JsonValueKind.String ? before.GetString() : null;
    }

    /// <summary>Gives a man a beard ("" for none), as <see cref="SetHairAsync"/> (bridge v10).</summary>
    public async Task SetBeardAsync(string username, string style) =>
        await SendAsync("setbeard", username, style).ConfigureAwait(false);

    /// <summary>
    /// Colours hair and beard (and their natural colour, as when a character is made), each channel 0 to 1
    /// (bridge v10).
    /// </summary>
    public async Task SetHairColorAsync(string username, BridgeColor color)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        await SendAsync("sethaircolor", username, color.R.ToString("0.####", inv), color.G.ToString("0.####", inv), color.B.ToString("0.####", inv))
            .ConfigureAwait(false);
    }

    // ---- zombie infection (bridge v10) ----

    /// <summary>
    /// Cures an online player's zombie infection, which a heal does not. Returns whether they were infected
    /// and whether the server still says so after the cure.
    /// </summary>
    public async Task<(bool WasInfected, bool Infected)> CureInfectionAsync(string username)
    {
        var data = await SendAsync("cureinfection", username).ConfigureAwait(false);
        static bool Flag(JsonElement d, string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return (Flag(data, "wasInfected"), Flag(data, "infected"));
    }

    // ---- weather (bridge v5) ----

    /// <summary>The weather settings the bridge can set.</summary>
    public enum ClimateSetting { Fog, Clouds, Wind, Temperature, Snow }

    /// <summary>
    /// Overrides weather settings (fog, clouds, snow 0-1; wind km/h; temperature °C), or gives one back to
    /// the game with a null value, all in one round trip. Players see it at the next ten-minute climate
    /// tick. Returns the world after them.
    /// </summary>
    public async Task<BridgeWorld> SetClimateAsync(IReadOnlyList<(ClimateSetting Setting, double? Value)> settings, CancellationToken ct = default)
    {
        var replies = await SendAsync(settings.Select(s => ("climate", new[]
        {
            s.Setting.ToString().ToLowerInvariant(),
            s.Value is { } v ? v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "off",
        })).ToList(), ct).ConfigureAwait(false);
        if (replies.FirstOrDefault(r => !r.Ok) is { } failed)
            throw new BridgeException(failed.Error ?? "The bridge reported an error.");
        return replies.Count == 0 ? new BridgeWorld() : replies[^1].Data.Deserialize(BridgeJson.Default.BridgeWorld) ?? new BridgeWorld();
    }

    /// <summary>Every weather setting back to the game.</summary>
    public async Task<BridgeWorld> ResetClimateAsync() =>
        (await SendAsync("climate", "reset").ConfigureAwait(false)).Deserialize(BridgeJson.Default.BridgeWorld) ?? new BridgeWorld();

    Task<JsonElement> VehicleAsync(string action, int id, string? script)
    {
        var idText = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(script) ? SendAsync(action, idText) : SendAsync(action, idText, script);
    }

    /// <summary>World, players and vehicles in one round trip.</summary>
    /// <param name="safehouses">Also the safehouses (bridge v7: an older bridge would answer "unknown action").</param>
    /// <param name="deathsAndZombies">Also the deaths and the zombies per area (bridge v8).</param>
    /// <param name="animalZones">Also the animal zones (bridge v22, which has all of the above too).</param>
    public async Task<BridgeSnapshot> SnapshotAsync(CancellationToken ct = default, bool safehouses = false, bool deathsAndZombies = false, bool animalZones = false)
    {
        var requests = new List<(string, string[])> { ("world", []), ("players", []), ("vehicles", []) };
        // always in these places: the replies are read by position
        if (safehouses || deathsAndZombies)
            requests.Add(safehouses ? ("safehouses", []) : ("ping", []));
        if (deathsAndZombies)
        {
            requests.Add(("deaths", []));
            requests.Add(("zombiecells", []));
        }
        if (animalZones)
            requests.Add(("animalzones", []));
        var replies = await SendAsync(requests, ct).ConfigureAwait(false);
        // one part failing (bridge v3 on B42 can't list vehicles) must not hide the others
        if (replies.All(r => !r.Ok))
            throw new BridgeException(replies[0].Error ?? "The bridge reported an error.");
        var problems = new[] { "world", "players", "vehicles", safehouses ? "safehouses" : "ping", "deaths", "zombies", "animal zones" }.Zip(replies)
            .Where(p => !p.Second.Ok).Select(p => $"{p.First}: {p.Second.Error}").ToList();
        return new BridgeSnapshot(
            replies[0].Ok ? replies[0].Data.Deserialize(BridgeJson.Default.BridgeWorld) ?? new BridgeWorld() : new BridgeWorld(),
            replies[1].Ok ? Deserialize(replies[1].Data, BridgeJson.Default.ListBridgePlayer) : [],
            replies[2].Ok ? Deserialize(replies[2].Data, BridgeJson.Default.ListBridgeVehicle) : [])
        {
            Safehouses = safehouses && replies.Count > 3 && replies[3].Ok ? Deserialize(replies[3].Data, BridgeJson.Default.ListBridgeSafehouse) : null,
            Deaths = replies.Count > 4 && replies[4].Ok ? Deserialize(replies[4].Data, BridgeJson.Default.ListBridgeDeath) : null,
            ZombieCells = replies.Count > 5 && replies[5].Ok ? Deserialize(replies[5].Data, BridgeJson.Default.ListBridgeZombieCell) : null,
            AnimalZones = replies.Count > 6 && replies[6].Ok ? Deserialize(replies[6].Data, BridgeJson.Default.ListBridgeAnimalZone) : null,
            Problem = problems.Count == 0 ? null : string.Join("; ", problems),
        };
    }

    /// <summary>
    /// An online player's inventory and, with <paramref name="details"/> (bridge v7), their sheet, in one round
    /// trip. The sheet is null when it was not asked or the bridge could not read it (the inventory still came).
    /// </summary>
    public async Task<(IReadOnlyList<BridgeItem> Items, BridgePlayerDetails? Details)> CharacterAsync(string username, bool details, CancellationToken ct = default)
    {
        var requests = new List<(string, string[])> { ("inventory", [username]) };
        if (details)
            requests.Add(("playerdetails", [username]));
        var replies = await SendAsync(requests, ct).ConfigureAwait(false);
        if (!replies[0].Ok)
            throw new BridgeException(replies[0].Error ?? "The bridge reported an error.");
        return (Deserialize(replies[0].Data, BridgeJson.Default.ListBridgeItem),
            replies.Count > 1 && replies[1].Ok ? replies[1].Data.Deserialize(BridgeJson.Default.BridgePlayerDetails) : null);
    }

    static List<T> Deserialize<T>(JsonElement data, System.Text.Json.Serialization.Metadata.JsonTypeInfo<List<T>> info) =>
        data.ValueKind == JsonValueKind.Array ? data.Deserialize(info) ?? [] : [];
}

public sealed record BridgeSnapshot(BridgeWorld World, IReadOnlyList<BridgePlayer> Players, IReadOnlyList<BridgeVehicle> Vehicles)
{
    /// <summary>The parts the bridge could not give (the rest of the snapshot is still valid).</summary>
    public string? Problem { get; init; }

    /// <summary>Null when they were not asked for (or could not be read): what was known before stays.</summary>
    public IReadOnlyList<BridgeSafehouse>? Safehouses { get; init; }

    /// <summary>The last deaths of players (bridge v8), oldest first; null when not asked for.</summary>
    public IReadOnlyList<BridgeDeath>? Deaths { get; init; }

    /// <summary>The zombies of the loaded areas per 10 x 10 squares (bridge v8); null when not asked for.</summary>
    public IReadOnlyList<BridgeZombieCell>? ZombieCells { get; init; }

    /// <summary>The zones designated for animals (bridge v22); null when not asked for.</summary>
    public IReadOnlyList<BridgeAnimalZone>? AnimalZones { get; init; }
}

public sealed record BridgePlayer
{
    public string Username { get; init; } = "";
    public string? DisplayName { get; init; }
    public string? Role { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }
    public bool? Dead { get; init; }
    public int? Health { get; init; }
    public bool? God { get; init; }
    public bool? Invisible { get; init; }
    public bool? Noclip { get; init; }
    public double? HoursSurvived { get; init; }
    public int? ZombieKills { get; init; }
    public string? Profession { get; init; }
    public string? SteamId { get; init; }
    public string? Vehicle { get; init; }

    /// <summary>Bridge v13: the id of that vehicle (absent with an older bridge).</summary>
    public int? VehicleId { get; init; }

    /// <summary>Bridge v10: the character's own name ("John Smith"), absent with an older bridge.</summary>
    public string? CharacterName { get; init; }

    /// <summary>Bridge v7: the zombies within about 30 squares (absent with an older bridge).</summary>
    public int? ZombiesNear { get; init; }
}

/// <summary>Bridge v7: what playerdetails adds to a player.</summary>
public sealed record BridgePlayerDetails
{
    public string Username { get; init; } = "";

    /// <summary>Bridge v10: the character's own name ("John Smith").</summary>
    public string? CharacterName { get; init; }
    public string? Profession { get; init; }
    // a bridge that leaves a list out gets an empty one: the generated deserializer would set null
    public List<string> Traits { get => _traits ?? []; init => _traits = value; }
    readonly List<string>? _traits;

    /// <summary>Bridge v16: the same traits with their ids, for taking one away; null with an older bridge.</summary>
    public List<BridgeTrait>? TraitList { get; init; }
    public List<BridgeSkill> Skills { get => _skills ?? []; init => _skills = value; }
    readonly List<BridgeSkill>? _skills;

    /// <summary>hunger, thirst, fatigue, endurance, stress, panic...: each 0 to 1 of its own range.</summary>
    public Dictionary<string, double?> Stats { get => _stats ?? []; init => _stats = value; }
    readonly Dictionary<string, double?>? _stats;
    public bool? Infected { get; init; }

    /// <summary>Body parts bitten.</summary>
    public int? Bitten { get; init; }
    public bool? OnFire { get; init; }
    public int? Health { get; init; }
    public double? HoursSurvived { get; init; }
    public int? ZombieKills { get; init; }

    /// <summary>Bridge v11: every part of the body with its health and wounds; null with an older bridge.</summary>
    public List<BridgeBodyPart>? Parts { get; init; }

    /// <summary>Bridge v11: what is held, worn and attached; null with an older bridge.</summary>
    public List<BridgeEquipment>? Equipment { get; init; }

    /// <summary>Bridge v11: the weight carried and the most the character can carry.</summary>
    public double? Weight { get; init; }
    public double? MaxWeight { get; init; }
    public bool? Asleep { get; init; }
}

public sealed record BridgeBodyPart
{
    /// <summary>The game's name for the part ("Left Hand"), in the server's language.</summary>
    public string Name { get; init; } = "";

    /// <summary>0 to 100.</summary>
    public int? Health { get; init; }

    /// <summary>What is wrong with it or done to it: "bitten", "bleeding", "bandaged"...</summary>
    public List<string> Conditions { get => _conditions ?? []; init => _conditions = value; }
    readonly List<string>? _conditions;
}

public sealed record BridgeEquipment
{
    /// <summary>"hand", "worn" or "attached".</summary>
    public string Kind { get; init; } = "";

    /// <summary>Where: "Primary hand", a body location (the game's name or its id, "base:jacket"), an attachment ("Belt Left").</summary>
    public string Slot { get; init; } = "";
    public string Name { get; init; } = "";
    public string? FullType { get; init; }

    /// <summary>0 (broken) to 1 (new); null for what does not wear out.</summary>
    public double? Condition { get; init; }
}

public sealed record BridgeSkill
{
    public string Name { get; init; } = "";
    public string? Category { get; init; }
    public int? Level { get; init; }

    /// <summary>Bridge v12: the id RCON's addxp takes ("Woodwork" for Carpentry); null with an older bridge.</summary>
    public string? Id { get; init; }

    /// <summary>Bridge v12: all the experience in this skill.</summary>
    public double? Xp { get; init; }

    /// <summary>Bridge v12: the experience gained within the current level.</summary>
    public double? LevelXp { get; init; }

    /// <summary>Bridge v12: the experience the next level takes from the start of this one (null at the last level).</summary>
    public double? NextXp { get; init; }

    /// <summary>
    /// Bridge v16: all the experience each level takes, level 1 first (ten of them); null with an older bridge.
    /// What setting a level needs: the game's own admin window adds, or takes away, the difference with addxp.
    /// </summary>
    public List<double>? Totals { get; init; }
}

public sealed record BridgeSafehouse
{
    /// <summary>The id the server knows it by now (given again to others as safehouses come and go).</summary>
    public string Id { get; init; } = "";
    public string? Title { get; init; }
    public string? Owner { get; init; }
    public List<string> Members { get => _members ?? []; init => _members = value; }
    readonly List<string>? _members;
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? W { get; init; }
    public int? H { get; init; }

    /// <summary>Milliseconds since 1970 (UTC).</summary>
    public long? LastVisited { get; init; }

    /// <summary>Members online now.</summary>
    public int? Online { get; init; }
}

public sealed record BridgeDeath
{
    /// <summary>Milliseconds since 1970 (UTC), real time.</summary>
    public long? Time { get; init; }
    public string Username { get; init; } = "";
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }

    /// <summary>
    /// The player who killed them, "zombie", "animal" or "animal:&lt;type&gt;" (bridge v10), or absent when the game
    /// does not say.
    /// </summary>
    public string? Killer { get; init; }
    public double? HoursSurvived { get; init; }
    public int? ZombieKills { get; init; }

    /// <summary>Bridge v10: the character's own name ("John Smith"), absent for older deaths.</summary>
    public string? CharacterName { get; init; }

    public DateTimeOffset? When => Time is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}

public sealed record BridgeZombieCell
{
    /// <summary>The corner of the area (squares).</summary>
    public int X { get; init; }
    public int Y { get; init; }

    /// <summary>Zombies in it.</summary>
    public int N { get; init; }
}

public sealed record BridgeHairStyles
{
    public bool Female { get; init; }

    /// <summary>The style now: empty or "Bald" for no hair.</summary>
    public string? Current { get; init; }

    public List<BridgeHairStyle> Styles { get => _styles ?? []; init => _styles = value; }
    readonly List<BridgeHairStyle>? _styles;

    /// <summary>Bridge v10: the hair colour now.</summary>
    public BridgeColor? HairColor { get; init; }

    /// <summary>Bridge v10, men only: the beard now ("" for none), its colour and the beards there are.</summary>
    public string? Beard { get; init; }
    public BridgeColor? BeardColor { get; init; }
    public List<BridgeHairStyle>? Beards { get; init; }

    /// <summary>
    /// Bridge v10: the hair colours the game offers when a character is made; null with an older bridge (the
    /// generated deserializer sets an absent property to null, whatever its initializer says).
    /// </summary>
    public List<BridgeColor>? Colors { get; init; }
}

/// <summary>A colour, each channel 0 to 1.</summary>
public sealed record BridgeColor
{
    public double R { get; init; }
    public double G { get; init; }
    public double B { get; init; }
}

public sealed record BridgeHairStyle
{
    /// <summary>The game's id of the style, as in hairStyles.xml.</summary>
    public string Name { get; init; } = "";

    /// <summary>The name players see, when the server has a translation for it.</summary>
    public string? Label { get; init; }

    /// <summary>Length: 0 bald, then longer.</summary>
    public int? Level { get; init; }
}

public sealed record BridgeWrecks
{
    public int Found { get; init; }
    public int Removed { get; init; }
}

public sealed record BridgeSpawn
{
    public int Spawned { get; init; }

    /// <summary>Types the server does not know (a mod it does not have), skipped.</summary>
    public List<string> Unknown { get => _unknown ?? []; init => _unknown = value; }
    readonly List<string>? _unknown;
}

/// <summary>Bridge v14: the containers that lost their liquid part, counted or replaced.</summary>
public sealed record BridgeFluidFix
{
    public int Found { get; init; }

    /// <summary>Replaced by a whole one.</summary>
    public int Fixed { get; init; }

    /// <summary>Left because the player wears it or has it attached (a bottle on the belt).</summary>
    public int Skipped { get; init; }

    /// <summary>Left because the game made no whole item of that type.</summary>
    public int Failed { get; init; }

    /// <summary>Of those found: carried by players, lying on a square (the ground, a table), inside crates and shelves.</summary>
    public int InInventories { get; init; }
    public int OnSquares { get; init; }
    public int InContainers { get; init; }

    /// <summary>Bridge v15: built things (a feeding trough, a rain collector); their part is made again in place.</summary>
    public int Built { get; init; }

    /// <summary>The players looked at, and the ground squares the server had loaded around them.</summary>
    public int Players { get; init; }
    public int Loaded { get; init; }
    public int Radius { get; init; }

    public List<BridgeBrokenFluid> Items { get => _items ?? []; init => _items = value; }
    readonly List<BridgeBrokenFluid>? _items;

    /// <summary>"3 × Bucket, 1 × Water Bottle": what was found, whoever has it, the most first.</summary>
    public string Describe() => string.Join(", ", Items
        .GroupBy(i => i.Name)
        .Select(g => (Name: g.Key, Count: g.Sum(i => i.Count)))
        .OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
        .Select(g => $"{g.Count} × {g.Name}"));

    /// <summary>Bridge v20, only in the look the bridge did by itself: when, in the server's milliseconds since 1970.</summary>
    public string? At { get; init; }
}

/// <summary>Bridge v20: whether the bridge fixes the broken containers and built things by itself, and its last look.</summary>
public sealed record BridgeAutoFix
{
    public bool Enabled { get; init; }

    /// <summary>How often it looks, with players online.</summary>
    public int Minutes { get; init; }

    /// <summary>The last look since the server started; null before the first.</summary>
    public BridgeFluidFix? Last { get; init; }
}

/// <summary>Bridge v18: the objects around a player.</summary>
public sealed record BridgeObjects
{
    public List<BridgeObject> Objects { get => _objects ?? []; init => _objects = value; }
    readonly List<BridgeObject>? _objects;

    /// <summary>The square of the player the list is around.</summary>
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }
    public int Radius { get; init; }
}

/// <summary>Bridge v18: an object of the world (not an item on the ground).</summary>
public sealed record BridgeObject
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }

    /// <summary>Its place in the square's list of objects when it was read.</summary>
    public int Index { get; init; }

    /// <summary>The tile it is drawn with ("lighting_indoor_02_48"); empty for a thing without one.</summary>
    public string? Sprite { get; init; }

    /// <summary>The name the game gives a thing that can be moved ("Double Fluorescent Wall Light"); null for the rest.</summary>
    public string? Name { get; init; }

    /// <summary>floor, wall, door, window, light, generator, tree, fire, built (by a player) or object.</summary>
    public string? Kind { get; init; }

    /// <summary>The items its containers hold: left on the ground when it is removed.</summary>
    public int Items { get; init; }

    public string Position => $"{X},{Y},{Z}";

    /// <summary>Its name, or what it is when the game has no name for it.</summary>
    public string Label => !string.IsNullOrEmpty(Name) ? Name : Kind switch
    {
        "floor" => "Floor",
        "wall" => "Wall",
        "door" => "Door",
        "window" => "Window",
        "light" => "Light",
        "generator" => "Generator",
        "tree" => "Tree",
        "fire" => "Fire",
        "built" => "Built by a player",
        _ => "Object",
    };

    public string KindText => Kind is { Length: > 0 } kind ? kind : "object";

    public string ItemsText => Items > 0 ? Items.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
}

/// <summary>Bridge v18: the generators near the players.</summary>
public sealed record BridgeGenerators
{
    public List<BridgeGenerator> Generators { get => _generators ?? []; init => _generators = value; }
    readonly List<BridgeGenerator>? _generators;

    /// <summary>Ground squares the server had loaded in the area looked at.</summary>
    public int Loaded { get; init; }
    public int Radius { get; init; }
}

public sealed record BridgeGenerator
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }

    /// <summary>0 to 100.</summary>
    public double? Fuel { get; init; }
    public int? Condition { get; init; }
    public bool On { get; init; }

    /// <summary>Wired to the building: only then it powers it.</summary>
    public bool Connected { get; init; }

    /// <summary>What it powers takes this much fuel per hour (the game's own figure).</summary>
    public double? Power { get; init; }

    public string Position => $"{X},{Y},{Z}";
    public string FuelText => Fuel is { } fuel ? fuel.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "?";
    public string ConditionText => Condition is { } condition ? condition.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%" : "?";
    public string StateText => (On ? "on" : "off") + (Connected ? "" : " · not connected");
    public bool IsLowOnFuel => Fuel is < 20;
    public bool IsWorn => Condition is < 30;

    /// <summary>What the switch of the row does now.</summary>
    public string SwitchText => On ? "Turn off" : "Turn on";
    public string ConnectText => Connected ? "Disconnect" : "Connect";
}

/// <summary>Bridge v18: the zombies of a box, floor by floor.</summary>
public sealed record BridgeZombiesIn
{
    public int Total { get; init; }
    public List<BridgeZombieFloor> Floors { get => _floors ?? []; init => _floors = value; }
    readonly List<BridgeZombieFloor>? _floors;
    public int Radius { get; init; }
}

public sealed record BridgeZombieFloor(int Z, int N);

/// <summary>Bridge v18: how the server is doing.</summary>
public sealed record BridgePerf
{
    /// <summary>The last minute, oldest first; fewer when the bridge has not been running that long.</summary>
    public List<BridgePerfSecond> Seconds { get => _seconds ?? []; init => _seconds = value; }
    readonly List<BridgePerfSecond>? _seconds;

    /// <summary>The updates a second the game aims at on a server (10).</summary>
    public int? Target { get; init; }
    public int? Players { get; init; }
    public int? Zombies { get; init; }
    public int? Vehicles { get; init; }

    /// <summary>
    /// Java memory in use, and the most the server may take, in megabytes (millions of bytes: the game's own
    /// figures, seen on a real server).
    /// </summary>
    public double? MemoryUsed { get; init; }
    public double? MemoryMax { get; init; }

    /// <summary>The game's own figures for an update, in milliseconds, when it keeps them.</summary>
    public double? UpdateAverage { get; init; }
    public double? UpdateMax { get; init; }

    /// <summary>The longest wait between two updates in the minute, in milliseconds.</summary>
    public int WorstWait => Seconds.Count == 0 ? 0 : Seconds.Max(s => s.Worst);

    /// <summary>Updates a second, on average over the minute.</summary>
    public double AverageTicks => Seconds.Count == 0 ? 0 : Seconds.Average(s => (double)s.Ticks);

    /// <summary>Waits longer than this many milliseconds.</summary>
    public int WaitsOver(int milliseconds) => Seconds.Count(s => s.Worst > milliseconds);
}

/// <summary>One second: how many updates it had, and the longest wait before one of them (ms).</summary>
public sealed record BridgePerfSecond(int Ticks, int Worst);

/// <summary>Bridge v17: a line written in the chat, as it went: under which name, how many were online, whether it was cut.</summary>
public sealed record BridgeChat(string Author, string Text, int Players, bool Cut);

/// <summary>Bridge v16: a trait of the game.</summary>
public sealed record BridgeTrait
{
    /// <summary>What settrait takes ("base:brave").</summary>
    public string Id { get; init; } = "";

    /// <summary>The name players see, in the server's language.</summary>
    public string Name { get; init; } = "";

    /// <summary>The points it costs at character creation: negative for the ones that give points back.</summary>
    public int? Cost { get; init; }
    public string? Description { get; init; }

    /// <summary>In the list of all traits: whether the player has it.</summary>
    public bool Has { get; init; }

    /// <summary>A drawback: it gives points back when a character is made.</summary>
    [JsonIgnore] public bool IsNegative => Cost is < 0;
}

/// <summary>Bridge v15: what repairing a player's gear did.</summary>
public sealed record BridgeGearRepair
{
    /// <summary>What the player holds, wears and has attached.</summary>
    public int Items { get; init; }

    /// <summary>Of those, the ones that were not as new.</summary>
    public int Repaired { get; init; }

    public List<string> Names { get => _names ?? []; init => _names = value; }
    readonly List<string>? _names;
}

/// <summary>Bridge v15: the animals of the players near the players online.</summary>
public sealed record BridgeAnimals
{
    public List<BridgeAnimal> Animals { get => _animals ?? []; init => _animals = value; }
    readonly List<BridgeAnimal>? _animals;

    /// <summary>Ground squares the server had loaded in the area looked at.</summary>
    public int Loaded { get; init; }
    public int Radius { get; init; }
}

public sealed record BridgeAnimal
{
    public int? Id { get; init; }

    /// <summary>The game's type ("cow", "hen"), and its name for players.</summary>
    public string? Type { get; init; }
    public string? TypeName { get; init; }
    public string? Breed { get; init; }

    /// <summary>The name its owner gave it, else the game's ("Holstein Cow").</summary>
    public string? Name { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }

    /// <summary>0 to 1.</summary>
    public double? Health { get; init; }

    /// <summary>0 (fed) to 1 (starving); the same for thirst.</summary>
    public double? Hunger { get; init; }
    public double? Thirst { get; init; }
    public bool? Female { get; init; }
    public bool? Baby { get; init; }

    /// <summary>The animal zone (pasture) it belongs to, if any.</summary>
    public string? Zone { get; init; }

    /// <summary>Bridge v16: "hutch" or "trailer" for an animal inside one (its position is the hutch's, the trailer's).</summary>
    public string? Place { get; init; }

    /// <summary>Bridge v21: whether it has young in it; null for those that can't (males, the kinds that lay eggs).</summary>
    public bool? Pregnant { get; init; }

    /// <summary>Bridge v21: whether its eggs are fertilized; null for those that can't (males, the kinds that don't lay).</summary>
    public bool? Fertilized { get; init; }

    /// <summary>Bridge v21: how far along, 0 to 1 (the young, or the fertilized eggs).</summary>
    public double? Pregnancy { get; init; }

    /// <summary>Bridge v21: its milk in litres, for those that have some to give; whether it can be milked now.</summary>
    public double? Milk { get; init; }
    public bool? CanMilk { get; init; }

    /// <summary>Bridge v21: its wool, for those that can be sheared.</summary>
    public double? Wool { get; init; }

    /// <summary>Bridge v21: its age in days, its weight in kilograms.</summary>
    public int? Age { get; init; }
    public double? Weight { get; init; }

    /// <summary>The zone, or where it is kept: "in a hutch", "in a trailer".</summary>
    [JsonIgnore]
    public string WhereText => Place switch
    {
        "hutch" => "in a hutch" + (string.IsNullOrEmpty(Zone) ? "" : " · " + Zone),
        "trailer" => "in a trailer",
        _ => Zone ?? "",
    };

    static string Percent(double? v) => v is { } value ? Math.Round(Math.Clamp(value, 0, 1) * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "";

    /// <summary>"Cow · Holstein", "Hen (young)".</summary>
    [JsonIgnore]
    public string KindText => (TypeName ?? Type ?? "") + (string.IsNullOrEmpty(Breed) ? "" : " · " + Breed) + (Baby == true ? " (young)" : "");

    [JsonIgnore] public string HealthText => Percent(Health);
    [JsonIgnore] public string HungerText => Percent(Hunger);
    [JsonIgnore] public string ThirstText => Percent(Thirst);

    /// <summary>"Pregnant 45%", "Fertilized 30%", "No", or nothing for those that can't be.</summary>
    [JsonIgnore]
    public string ExpectingText => Pregnant == true ? ("Pregnant " + Percent(Pregnancy)).Trim()
        : Fertilized == true ? ("Fertilized " + Percent(Pregnancy)).Trim()
        : Pregnant == false || Fertilized == false ? "No" : "";

    /// <summary>For the list's order: those expecting by how far along, after them those not, nothing for those that can't be.</summary>
    [JsonIgnore]
    public double? ExpectingOrder => Pregnant == true || Fertilized == true ? 1 + (Pregnancy ?? 0)
        : Pregnant == false || Fertilized == false ? 0 : null;

    /// <summary>The game calls one this far along ready.</summary>
    [JsonIgnore] public bool IsDue => Pregnant == true && Pregnancy is >= 0.85;

    /// <summary>What can be taken from it: "Milk 3.5 L", "Wool 6".</summary>
    [JsonIgnore]
    public string ProduceText => Milk is > 0.1 ? "Milk " + Milk.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " L"
        : Wool is >= 1 ? "Wool " + Wool.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "";

    /// <summary>For the list's order: milk apart from wool, by the amount <see cref="ProduceText"/> says.</summary>
    [JsonIgnore] public string ProduceKind => Milk is > 0.1 ? "Milk" : Wool is >= 1 ? "Wool" : "";
    [JsonIgnore] public double? ProduceAmount => Milk is > 0.1 ? Milk : Wool is >= 1 ? Wool : null;

    [JsonIgnore] public bool HasProduce => CanMilk == true || Wool is >= 1;

    [JsonIgnore] public string AgeText => Age is { } days ? days.ToString(System.Globalization.CultureInfo.InvariantCulture) + " d" : "";

    /// <summary>In kilograms, under one in grams, as the game says it.</summary>
    [JsonIgnore]
    public string WeightText => Weight switch
    {
        null => "",
        > 1 => Weight.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " kg",
        _ => (Weight.Value * 1000).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " g",
    };

    /// <summary>Hungry or thirsty enough to worry about.</summary>
    [JsonIgnore] public bool IsHungry => Hunger is >= 0.6;
    [JsonIgnore] public bool IsThirsty => Thirst is >= 0.6;
}

/// <summary>A zone players designated for animals; a pasture of several joined zones is one of these each.</summary>
public sealed record BridgeAnimalZone
{
    public string? Name { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }
    public int? W { get; init; }
    public int? H { get; init; }

    /// <summary>"North pasture, 20 x 15".</summary>
    [JsonIgnore]
    public string Description => $"{(string.IsNullOrEmpty(Name) ? "Animal zone" : Name)}, {W} x {H}" + (Z is { } z and not 0 ? $", floor {z}" : "");
}

public sealed record BridgeAnimalKind
{
    /// <summary>The game's type ("cow", "hen"), and its name for players.</summary>
    public string Type { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>The group it is filed under ("cow" for cows, bulls and calves), and its name for players.</summary>
    public string? Group { get; init; }
    public string? GroupName { get; init; }
    public List<BridgeAnimalBreed> Breeds { get => _breeds ?? []; init => _breeds = value; }
    readonly List<BridgeAnimalBreed>? _breeds;
}

public sealed record BridgeAnimalBreed
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
}

public sealed record BridgeAnimalSpawn
{
    public int Spawned { get; init; }
}

public sealed record BridgeBrokenFluid
{
    /// <summary>The player who carries it; empty for one in the world.</summary>
    public string Where { get; init; } = "";
    public string FullType { get; init; } = "";
    public string Name { get; init; } = "";
    public int Count { get; init; }
}

public sealed record BridgeGroundItems
{
    /// <summary>Items that would be (or were) removed.</summary>
    public int Found { get; init; }
    public int Removed { get; init; }

    /// <summary>Items left because they are inside a safehouse.</summary>
    public int InSafehouses { get; init; }

    /// <summary>Items left because they are not on the floor: put on a table, a shelf, a counter.</summary>
    public int OnFurniture { get; init; }

    /// <summary>Ground squares of the area the server had loaded (none: nobody is near).</summary>
    public int Loaded { get; init; }
}

public sealed record BridgeItem
{
    public string Container { get; init; } = "";

    /// <summary>The container without the "Inventory > " every bag's path starts with: "School Bag #2".</summary>
    [JsonIgnore]
    public string ContainerShort => Container.StartsWith("Inventory > ", StringComparison.Ordinal) ? Container["Inventory > ".Length..] : Container;

    public string FullType { get; init; } = "";
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public bool Equipped { get; init; }

    /// <summary>
    /// Bridge v16: the name the game shows in the inventory when it says more than <see cref="Name"/> ("Empty
    /// Bucket", "Bucket of Water", "Jacket (Worn)"); null when it is the same, or the items of the row differ.
    /// </summary>
    public string? Shown { get; init; }

    /// <summary>The name to show: the game's own when the bridge gives it.</summary>
    [JsonIgnore] public string ShownName => string.IsNullOrEmpty(Shown) ? Name : Shown;

    // Bridge v14: the state of the items of the row, the worst of them; each null when it does not apply
    // (or with an older bridge).

    /// <summary>0 (broken) to 1 (new): weapons, clothes, and anything damaged.</summary>
    public double? Condition { get; init; }

    /// <summary>What is left of something that runs down (a battery, a lighter), 0 to 1.</summary>
    public double? Uses { get; init; }

    /// <summary>How full something that holds liquids is, 0 to 1.</summary>
    public double? Fill { get; init; }

    /// <summary>Whether water can be added to it (false: a can of petrol).</summary>
    public bool? Water { get; init; }

    /// <summary>Clothes, bags and weapons: blood and dirt can be taken off.</summary>
    public bool? Washable { get; init; }
    public bool? Dirty { get; init; }
}

public sealed record BridgeVehicle
{
    public int? Id { get; init; }
    public string? Script { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }
    public string? Driver { get; init; }
    public bool? EngineRunning { get; init; }

    /// <summary>Bridge v13: the parts that are gone (a wheel, a window, the battery...); null with an older bridge.</summary>
    public List<string>? Missing { get; init; }

    /// <summary>"2: Front Left Tire, Battery", or empty when nothing is missing or the bridge does not say.</summary>
    public string MissingText => Missing is { Count: > 0 } m ? $"{m.Count}: {string.Join(", ", m)}" : "";
}

/// <summary>Bridge v13: a vehicle as the game's mechanics window shows it.</summary>
public sealed record BridgeVehicleDetails
{
    public int? Id { get; init; }
    public string? Script { get; init; }

    /// <summary>The name players see ("Chevalier Dart"), in the server's language.</summary>
    public string? Name { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Z { get; init; }

    /// <summary>"Standard", "Heavy-Duty", "Sports": which mechanics skill book it goes with.</summary>
    public string? Kind { get; init; }

    /// <summary>The game's overall condition: the mean of every part, one that is gone as 0.</summary>
    public double? Condition { get; init; }
    public double? Mass { get; init; }

    /// <summary>In hp.</summary>
    public double? EnginePower { get; init; }
    public double? EngineQuality { get; init; }
    public double? EngineLoudness { get; init; }
    public bool? EngineRunning { get; init; }

    /// <summary>0 to 1.</summary>
    public double? Rust { get; init; }
    public bool? Hotwired { get; init; }
    public bool? KeyInIgnition { get; init; }

    public List<BridgeSeat> Seats { get => _seats ?? []; init => _seats = value; }
    readonly List<BridgeSeat>? _seats;

    public List<BridgeVehiclePart> Parts { get => _parts ?? []; init => _parts = value; }
    readonly List<BridgeVehiclePart>? _parts;
}

/// <summary>Who sits where: seat 0 is the driver's.</summary>
public sealed record BridgeSeat
{
    public int Seat { get; init; }
    public string Username { get; init; } = "";
}

public sealed record BridgeVehiclePart
{
    /// <summary>The game's id ("TireFrontLeft"): what repairpart wants.</summary>
    public string Id { get; init; } = "";

    /// <summary>The name players see, in the server's language.</summary>
    public string Name { get; init; } = "";

    /// <summary>The game's category ("tire", "engine", "door"...), and its name for players.</summary>
    public string Category { get; init; } = "";
    public string CategoryName { get; init; } = "";

    /// <summary>0 to 100.</summary>
    public int? Condition { get; init; }

    /// <summary>The part takes an item and has none: a wheel taken off, a window gone.</summary>
    public bool Missing { get; init; }

    /// <summary>False for a part of the body itself (the engine): nothing to install or take off.</summary>
    public bool TakesItem { get; init; }

    /// <summary>The item installed ("Regular Tire").</summary>
    public string? Item { get; init; }

    /// <summary>What a tyre or the tank holds ("Air", "Gasoline"), how much, and how much it takes.</summary>
    public string? Content { get; init; }
    public double? Amount { get; init; }
    public double? Capacity { get; init; }

    /// <summary>The battery's charge, 0 to 1.</summary>
    public double? Charge { get; init; }

    /// <summary>A door or a window.</summary>
    public bool? Open { get; init; }
    public bool? Locked { get; init; }
}

/// <summary>What the repair of one part did (bridge v13).</summary>
public sealed record BridgePartRepair
{
    public string Part { get; init; } = "";
    public bool WasMissing { get; init; }

    /// <summary>Still gone: no item could be made for it.</summary>
    public bool Missing { get; init; }
    public int? Before { get; init; }
    public int? Condition { get; init; }
}

/// <summary>What a complete repair did (bridge v13; all empty with an older bridge).</summary>
public sealed record BridgeRepair
{
    /// <summary>The parts that were gone before the repair.</summary>
    public List<string> Missing { get => _missing ?? []; init => _missing = value; }
    readonly List<string>? _missing;

    /// <summary>Of those, the ones the game's own repair left out and the bridge installed itself.</summary>
    public List<string> Installed { get => _installed ?? []; init => _installed = value; }
    readonly List<string>? _installed;

    /// <summary>The parts still gone after it (nothing could be put there).</summary>
    public List<string> StillMissing { get => _stillMissing ?? []; init => _stillMissing = value; }
    readonly List<string>? _stillMissing;

    /// <summary>The vehicle, when it was found through the player in it.</summary>
    public string? Vehicle { get; init; }
    public int? Id { get; init; }

    /// <summary>"3 missing parts put back (Front Left Tire, ...)" and what is still missing, for the status bar.</summary>
    public string Describe()
    {
        var text = "";
        if (Missing.Count > 0)
        {
            int back = Missing.Count - StillMissing.Count;
            if (back > 0)
                text += $" {back} missing part{(back == 1 ? "" : "s")} put back ({string.Join(", ", Missing.Except(StillMissing))}).";
        }
        if (StillMissing.Count > 0)
            text += $" Still missing: {string.Join(", ", StillMissing)}.";
        return text;
    }
}

public sealed record BridgeWorld
{
    public int? Year { get; init; }
    public int? Month { get; init; }
    public int? Day { get; init; }
    public int? Hour { get; init; }
    public int? Minute { get; init; }
    public int? WorldAgeHours { get; init; }
    public double? Temperature { get; init; }
    public double? Rain { get; init; }
    public double? Fog { get; init; }
    public double? Clouds { get; init; }

    /// <summary>km/h.</summary>
    public double? Wind { get; init; }

    /// <summary>Whether precipitation falls as snow.</summary>
    public bool? Snow { get; init; }

    // bridge v5: the weather SpiffoCON set (absent: the game decides)
    public double? AdminFog { get; init; }
    public double? AdminClouds { get; init; }

    /// <summary>km/h.</summary>
    public double? AdminWind { get; init; }

    /// <summary>°C.</summary>
    public double? AdminTemperature { get; init; }

    /// <summary>Snowfall 0-1.</summary>
    public double? AdminSnow { get; init; }

    /// <summary>Only in the reply to a time change: the hours the clock skipped forward.</summary>
    public double? SkippedHours { get; init; }
    public int? ZombiesLoaded { get; init; }
    public int? Players { get; init; }

    /// <summary>Bridge v20: the bridge's own look for broken containers and built things.</summary>
    public BridgeAutoFix? AutoFix { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(List<BridgePlayer>))]
[JsonSerializable(typeof(List<BridgeItem>))]
[JsonSerializable(typeof(List<BridgeVehicle>))]
[JsonSerializable(typeof(BridgeWorld))]
[JsonSerializable(typeof(List<BridgeSafehouse>))]
[JsonSerializable(typeof(BridgePlayerDetails))]
[JsonSerializable(typeof(BridgeGroundItems))]
[JsonSerializable(typeof(BridgeSpawn))]
[JsonSerializable(typeof(List<BridgeAnimalZone>))]
[JsonSerializable(typeof(List<BridgeAnimalKind>))]
[JsonSerializable(typeof(BridgeAnimalSpawn))]
[JsonSerializable(typeof(List<BridgeDeath>))]
[JsonSerializable(typeof(List<BridgeZombieCell>))]
[JsonSerializable(typeof(BridgeWrecks))]
[JsonSerializable(typeof(BridgeHairStyles))]
[JsonSerializable(typeof(BridgeRepair))]
[JsonSerializable(typeof(BridgeVehicleDetails))]
[JsonSerializable(typeof(BridgePartRepair))]
[JsonSerializable(typeof(BridgeFluidFix))]
[JsonSerializable(typeof(BridgeAutoFix))]
[JsonSerializable(typeof(BridgeGearRepair))]
[JsonSerializable(typeof(List<BridgeTrait>))]
[JsonSerializable(typeof(BridgeAnimals))]
[JsonSerializable(typeof(BlackBoxLine))]
[JsonSerializable(typeof(BridgeObjects))]
[JsonSerializable(typeof(BridgeGenerators))]
[JsonSerializable(typeof(BridgeGenerator))]
[JsonSerializable(typeof(BridgeZombiesIn))]
[JsonSerializable(typeof(BridgePerf))]
internal sealed partial class BridgeJson : JsonSerializerContext;
