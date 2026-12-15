using SpiffoCON.Core.Bridge;

namespace SpiffoCON.Core.Tests;

public sealed class BridgeTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("spiffocon-bridge").FullName;
    readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Cancel();
        Thread.Sleep(100);
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Answers like bridge/SpiffoCONBridge/.../SpiffoCONBridge.lua does.</summary>
    /// <param name="v2">Behave like bridge v2: no END needed, and the END line answered as a request.</param>
    void RunFakeBridge(Func<string, string[], string> reply, bool v2 = false)
    {
        _ = Task.Run(async () =>
        {
            long last = 0;
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(50);
                var path = Path.Combine(_dir, BridgeClient.InFile);
                if (!File.Exists(path))
                    continue;
                string[] lines;
                try { lines = File.ReadAllLines(path); } catch (IOException) { continue; }
                // like bridge v3: a batch counts once its END line is there, and END is not a request
                if (lines.Length == 0 || !long.TryParse(lines[0]["SEQ ".Length..], out var seq) || seq == last || (!v2 && !lines.Contains($"END {seq}")))
                    continue;
                last = seq;
                var output = new List<string> { $"SEQ {seq}" };
                foreach (var line in lines.Skip(1).Where(l => l.Length > 0 && (v2 || l != $"END {seq}")))
                {
                    var parts = line.Split('\t');
                    // v2 reads "END n" as a request with no action
                    output.Add(parts.Length < 2
                        ? $$"""{"id":"{{parts[0]}}","ok":false,"error":"unknown action nil"}"""
                        : reply(parts[1], parts[2..]).Replace("$ID", parts[0]));
                }
                output.Add($"END {seq}");
                File.WriteAllText(Path.Combine(_dir, BridgeClient.OutFile), string.Join("\n", output) + "\n");
            }
        });
    }

    [Fact]
    public async Task The_weather_is_set_in_one_batch_and_read_back()
    {
        var asked = new List<string>();
        RunFakeBridge((action, args) =>
        {
            lock (asked)
                asked.Add(action + " " + string.Join(" ", args));
            return action == "climate" && args is ["wind", _]
                ? """{"id":"$ID","ok":true,"data":{"fog":0.8,"wind":60,"adminFog":0.8,"adminWind":60,"adminTemperature":-10,"adminSnow":0.5}}"""
                : """{"id":"$ID","ok":true,"data":{"fog":0.8,"adminFog":0.8}}""";
        });
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var world = await client.SetClimateAsync(
        [
            (BridgeClient.ClimateSetting.Fog, 0.8),
            (BridgeClient.ClimateSetting.Clouds, null),
            (BridgeClient.ClimateSetting.Wind, 60),
        ]);
        // one batch, in order, "off" for a setting given back; the last reply is the world after them all
        Assert.Equal(["climate fog 0.8", "climate clouds off", "climate wind 60"], asked);
        Assert.Equal((0.8, 60.0, -10.0, 0.5), (world.AdminFog, world.AdminWind, world.AdminTemperature, world.AdminSnow));
        Assert.Null(world.AdminClouds);
    }

    [Fact]
    public async Task A_v2_bridge_still_answers_the_snapshot()
    {
        // 0.9.5 regression: v2 answered the END line as one more (failed) request
        RunFakeBridge((action, args) => action switch
        {
            "world" => """{"id":"$ID","ok":true,"data":{"hour":12}}""",
            _ => """{"id":"$ID","ok":true,"data":[]}""",
        }, v2: true);
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var snapshot = await client.SnapshotAsync();
        Assert.Empty(snapshot.Players);
    }

    [Fact]
    public async Task A_failing_part_of_the_snapshot_does_not_hide_the_rest()
    {
        // bridge v3 on B42: getVehicles() is a Set, so "vehicles" fails once a car is loaded
        RunFakeBridge((action, args) => action switch
        {
            "world" => """{"id":"$ID","ok":true,"data":{"hour":12}}""",
            "players" => """{"id":"$ID","ok":true,"data":[{"username":"rj"}]}""",
            _ => """{"id":"$ID","ok":false,"error":"Object tried to call nil in vehicles"}""",
        });
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var snapshot = await client.SnapshotAsync();
        Assert.Equal("rj", Assert.Single(snapshot.Players).Username);
        Assert.Empty(snapshot.Vehicles);
        Assert.Contains("vehicles: Object tried to call nil", snapshot.Problem);
    }

    [Fact]
    public async Task A_v9_hair_reply_has_no_beards_nor_colours()
    {
        // bridge v9 answers hairstyles with the styles only: what v10 adds is absent, not empty
        RunFakeBridge((action, args) => action switch
        {
            "hairstyles" => """{"id":"$ID","ok":true,"data":{"female":true,"current":"","styles":[{"name":"Bald","level":0},{"name":"Long2","label":"Long","level":3}]}}""",
            // a reply that leaves its lists out: empty lists, not null (the generated deserializer sets null)
            "playerdetails" => """{"id":"$ID","ok":true,"data":{"username":"kate"}}""",
            _ => """{"id":"$ID","ok":false,"error":"unknown action x"}""",
        });
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var styles = await client.HairStylesAsync("kate");
        Assert.Equal(2, styles.Styles.Count);
        Assert.Null(styles.Colors);
        Assert.Null(styles.Beards);
        Assert.Null(styles.HairColor);

        var details = await client.PlayerDetailsAsync("kate");
        Assert.Empty(details.Traits);
        Assert.Empty(details.Skills);
        Assert.Empty(details.Stats);
    }

    [Fact]
    public async Task Typed_calls_parse_the_bridge_replies()
    {
        RunFakeBridge((action, args) => action switch
        {
            "ping" => """{"id":"$ID","ok":true,"data":{"version":1,"players":1}}""",
            "players" => """{"id":"$ID","ok":true,"data":[{"username":"rj","role":"admin","x":10600,"y":9400,"z":0,"health":87,"god":false,"vehicle":"Base.CarNormal","hoursSurvived":12.5}]}""",
            "inventory" => """{"id":"$ID","ok":true,"data":[{"container":"Inventory","fullType":"Base.Axe","name":"Axe","count":1,"equipped":true},{"container":"Inventory > Big Hiking Bag","fullType":"Base.Nails","name":"Nails","count":42,"equipped":false}]}""",
            "vehicles" => """{"id":"$ID","ok":true,"data":[]}""",
            "heal" => """{"id":"$ID","ok":true,"data":{"health":100}}""",
            "removeitem" when args is ["rj", "Base.Nails", "5"] => """{"id":"$ID","ok":true,"data":{"removed":5,"skippedWorn":0}}""",
            "removevehicle" => """{"id":"$ID","ok":false,"error":"no vehicle with id 7 (it may be in an area no player has loaded)"}""",
            _ => """{"id":"$ID","ok":false,"error":"unknown action x"}""",
        });
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { PollInterval = TimeSpan.FromMilliseconds(50) };

        Assert.Equal(1, await client.PingAsync());
        var player = Assert.Single(await client.PlayersAsync());
        Assert.Equal(("rj", "admin", 10600, 87, "Base.CarNormal", 12.5), (player.Username, player.Role, player.X, player.Health, player.Vehicle, player.HoursSurvived));
        var items = await client.InventoryAsync("rj");
        Assert.Equal(42, items[1].Count);
        Assert.True(items[0].Equipped);
        Assert.Empty(await client.VehiclesAsync());
        Assert.Equal(100, await client.HealAsync("rj"));
        Assert.Equal((5, 0), await client.RemoveItemAsync("rj", "Base.Nails", 5));
        var gone = await Assert.ThrowsAsync<BridgeException>(() => client.RemoveVehicleAsync(7));
        Assert.Contains("no vehicle with id 7", gone.Message);
        var ex = await Assert.ThrowsAsync<BridgeException>(() => client.SendAsync("nope"));
        Assert.Contains("unknown action", ex.Message);
    }

    [Fact]
    public async Task No_bridge_times_out_with_advice()
    {
        var client = new BridgeClient(new LocalBridgeFiles(_dir)) { Timeout = TimeSpan.FromMilliseconds(400), PollInterval = TimeSpan.FromMilliseconds(50) };
        var ex = await Assert.ThrowsAsync<BridgeException>(() => client.PingAsync());
        Assert.Contains("PauseEmpty", ex.Message);
        Assert.StartsWith("SEQ ", File.ReadAllText(Path.Combine(_dir, BridgeClient.InFile)));
    }

    [Fact]
    public void The_bridge_version_is_the_same_in_the_script_the_mod_info_and_the_workshop_description()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Bridge");
        string Found(string file, string pattern) =>
            System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(folder, file)), pattern, System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value;
        var script = Found("SpiffoCONBridge.lua", @"^local VERSION = (\d+)");
        Assert.NotEqual("", script);
        Assert.Equal(script, Found("mod.info", @"^modversion=(\d+)"));
        Assert.Equal(script, Found("workshop.txt", @"^description=Bridge version (\d+)\."));

        // what the Workshop page is for: found by anyone, and it says where SpiffoCON itself is
        var workshop = File.ReadAllText(Path.Combine(folder, "workshop.txt"));
        Assert.Contains("visibility=public", workshop);
        Assert.Contains("https://github.com/FirekeeperPhate/SpiffoCON/releases/latest", workshop);
    }

    [Fact]
    public void Export_keeps_the_workshop_id_of_an_earlier_upload()
    {
        var source = Path.Combine(_dir, "src");
        Directory.CreateDirectory(Path.Combine(source, "Contents", "mods", "SpiffoCONBridge", "42"));
        File.WriteAllText(Path.Combine(source, "workshop.txt"), "version=1\ntitle=SpiffoCON Bridge\n");
        File.WriteAllText(Path.Combine(source, "Contents", "mods", "SpiffoCONBridge", "42", "mod.info"), "id=SpiffoCONBridge\n");
        var workshop = Path.Combine(_dir, "Workshop");

        var target = BridgeMod.ExportForUpload(source, workshop);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "mods", "SpiffoCONBridge", "42", "mod.info")));
        Assert.Null(BridgeMod.ReadWorkshopId(workshop));

        // the game adds the id after the first upload
        File.AppendAllText(Path.Combine(target, "workshop.txt"), "id=3790000001\n");
        BridgeMod.ExportForUpload(source, workshop);
        Assert.Equal("3790000001", BridgeMod.ReadWorkshopId(workshop));
    }

    [Fact]
    public async Task Requests_cannot_break_the_line_format()
    {
        var client = new BridgeClient(new LocalBridgeFiles(_dir));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync("inventory", "a\tb"));
    }

    [Theory]
    [InlineData("/home/pz/Zomboid/Lua", "/home/pz/Zomboid/Lua", "/home/pz/Zomboid/mod_storage/spiffoconbridge")]
    [InlineData("/home/pz/Zomboid/Lua/", "/home/pz/Zomboid/Lua", "/home/pz/Zomboid/mod_storage/spiffoconbridge")]
    [InlineData("/home/pz/Zomboid/mod_storage/spiffoconbridge", "/home/pz/Zomboid/Lua", "/home/pz/Zomboid/mod_storage/spiffoconbridge")]
    [InlineData("/Zomboid/Lua", "/Zomboid/Lua", "/Zomboid/mod_storage/spiffoconbridge")]
    [InlineData("Lua", "Lua", "mod_storage/spiffoconbridge")]
    public void The_storage_folder_is_the_sibling_of_the_Lua_folder(string folder, string lua, string storage)
    {
        Assert.Equal((lua, storage), BridgeFolders.Of(folder, '/'));
    }

    [Fact]
    public void A_local_folder_splits_with_backslashes()
    {
        Assert.Equal((@"C:\pz\Zomboid\Lua", @"C:\pz\Zomboid\mod_storage\spiffoconbridge"), BridgeFolders.Of(@"C:\pz\Zomboid\Lua", '\\'));
        Assert.Equal((@"C:\pz\Zomboid\Lua", @"C:\pz\Zomboid\mod_storage\spiffoconbridge"), BridgeFolders.Of(@"C:\pz\Zomboid\mod_storage\spiffoconbridge\", '\\'));
    }

    /// <summary>
    /// Game 42.23: the mod's files are written only in Zomboid/mod_storage/spiffoconbridge, read there first and
    /// then in Zomboid/Lua (zombie.Lua.ModStorage.existingFile).
    /// </summary>
    [Fact]
    public async Task A_42_23_server_answers_through_mod_storage()
    {
        var lua = Path.Combine(_dir, "Zomboid", "Lua");
        var storage = Path.Combine(_dir, "Zomboid", "mod_storage", "spiffoconbridge");
        Directory.CreateDirectory(lua);
        Directory.CreateDirectory(storage);
        // what an older bridge left in Zomboid/Lua: never taken for an answer
        File.WriteAllText(Path.Combine(lua, BridgeClient.OutFile), "SEQ 1\nEND 1\n");
        _ = Task.Run(async () =>
        {
            long last = 0;
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(50);
                var path = Path.Combine(storage, BridgeClient.InFile);
                if (!File.Exists(path))
                    path = Path.Combine(lua, BridgeClient.InFile);
                if (!File.Exists(path))
                    continue;
                string[] lines;
                try { lines = File.ReadAllLines(path); } catch (IOException) { continue; }
                if (lines.Length == 0 || !long.TryParse(lines[0]["SEQ ".Length..], out var seq) || seq == last || !lines.Contains($"END {seq}"))
                    continue;
                last = seq;
                var output = new List<string> { $"SEQ {seq}" };
                foreach (var line in lines.Skip(1).Where(l => l.Length > 0 && l != $"END {seq}"))
                    output.Add($$$"""{"id":"{{{line.Split('\t')[0]}}}","ok":true,"data":{"version":23,"players":0}}""");
                output.Add($"END {seq}");
                File.WriteAllText(Path.Combine(storage, BridgeClient.OutFile), string.Join("\n", output) + "\n");
            }
        });
        var files = new LocalBridgeFiles(lua);
        var client = new BridgeClient(files) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var data = await client.SendAsync("ping");
        Assert.Equal(23, data.GetProperty("version").GetInt32());
        // the request went where the game reads first, and stays in Zomboid/Lua for an older game
        Assert.True(File.Exists(Path.Combine(storage, BridgeClient.InFile)));
        Assert.True(File.Exists(Path.Combine(lua, BridgeClient.InFile)));
        Assert.Contains("mod_storage", files.Description);
    }

    [Fact]
    public async Task The_newer_of_the_two_files_is_read()
    {
        var lua = Path.Combine(_dir, "Zomboid", "Lua");
        var storage = Path.Combine(_dir, "Zomboid", "mod_storage", "spiffoconbridge");
        Directory.CreateDirectory(lua);
        Directory.CreateDirectory(storage);
        var files = new LocalBridgeFiles(lua);
        File.WriteAllText(Path.Combine(lua, BlackBox.File), "old");
        File.WriteAllText(Path.Combine(storage, BlackBox.File), "new");
        File.SetLastWriteTimeUtc(Path.Combine(lua, BlackBox.File), DateTime.UtcNow.AddDays(-30));
        Assert.Equal("new", await files.ReadAsync(BlackBox.File));
        // a server back on an older game writes in Zomboid/Lua again
        File.SetLastWriteTimeUtc(Path.Combine(lua, BlackBox.File), DateTime.UtcNow.AddMinutes(5));
        Assert.Equal("old", await files.ReadAsync(BlackBox.File));
        Assert.Null(await files.ReadAsync("missing.txt"));
    }

    [Fact]
    public async Task Without_mod_storage_only_the_Lua_folder_is_used()
    {
        var lua = Path.Combine(_dir, "Zomboid", "Lua");
        Directory.CreateDirectory(lua);
        var files = new LocalBridgeFiles(lua);
        await files.WriteAsync(BridgeClient.InFile, "SEQ 5\nEND 5\n");
        Assert.Equal("SEQ 5\nEND 5\n", File.ReadAllText(Path.Combine(lua, BridgeClient.InFile)));
        Assert.False(Directory.Exists(Path.Combine(_dir, "Zomboid", "mod_storage")));
        Assert.Equal("Folder: " + lua, files.Description);
    }
}
