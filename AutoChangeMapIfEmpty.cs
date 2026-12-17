using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace AutoChangeMapIfEmpty;

[MinimumApiVersion(369)]
public sealed class AutoChangeMapIfEmpty : BasePlugin, IPluginConfig<AutoChangeMapIfEmptyConfig>
{
    public override string ModuleName => "AutoChangeMapIfEmpty";
    public override string ModuleVersion => "1.1.2";
    public override string ModuleAuthor => "Miksen";
    public override string ModuleDescription => "Reloads the startup map after the server stays empty (no valid players) for a configurable time.";

    public AutoChangeMapIfEmptyConfig Config { get; set; } = new();

    private CounterStrikeSharp.API.Modules.Timers.Timer? _checkTimer;
    private float _emptySeconds;
    private bool _changePending;

    // Command that reloads the startup map, e.g. "changelevel de_dust2" or "host_workshop_map 3070077001".
    private string? _startupCommand;

    // Name of the map the startup command loads (the first map after boot), when known.
    private string? _startupMapName;

    // "+map" value of a "+host_workshop_map <id> +map <placeholder>" launch (usually "<empty>").
    // It starts first and is not the startup map.
    private string? _placeholderMapName;

    public void OnConfigParsed(AutoChangeMapIfEmptyConfig config)
    {
        Config = config;

        if (Config.CheckIntervalSeconds < 1.0f)
            Config.CheckIntervalSeconds = 1.0f;
        if (Config.EmptyMinutesBeforeChange < 1)
            Config.EmptyMinutesBeforeChange = 1;
    }

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnMapStart>(mapName =>
        {
            ResetState();
            // The first map after boot is the startup map. After a hot reload it is unknown.
            if (!hotReload && _startupMapName == null && IsStartupMapCandidate(mapName))
                _startupMapName = mapName;
        });

        ResetState();
        _startupCommand = DetectStartupCommand(hotReload);
        _placeholderMapName = DetectPlaceholderMap(_startupCommand);
        if (!hotReload)
        {
            try
            {
                if (IsStartupMapCandidate(Server.MapName))
                    _startupMapName = Server.MapName;
            }
            catch
            {
                // No map is up yet; OnMapStart sets it.
            }
        }
        if (_startupCommand != null)
            Logger.LogInformation("Startup map detected: {Command}", _startupCommand);
        else
            Logger.LogWarning("Could not detect startup map — will reload the current map instead.");

        _checkTimer = AddTimer(Config.CheckIntervalSeconds, OnCheck, TimerFlags.REPEAT);
    }

    public override void Unload(bool hotReload)
    {
        _checkTimer?.Kill();
        _checkTimer = null;
    }

    private void ResetState()
    {
        _emptySeconds = 0.0f;
        _changePending = false;
    }

    private void OnCheck()
    {
        if (_changePending)
            return;

        int valid = CountValidPlayers();

        // Any real player present -> never change, reset the empty timer.
        if (valid > 0)
        {
            _emptySeconds = 0.0f;
            return;
        }

        // Server empty (bots/CSTV don't count). Accumulate toward the threshold.
        _emptySeconds += Config.CheckIntervalSeconds;

        float threshold = Config.EmptyMinutesBeforeChange * 60.0f;
        if (_emptySeconds < threshold)
            return;

        ChangeMap();
        _emptySeconds = 0.0f;
    }

    // Counts connected humans only. Bots and CSTV/HLTV are excluded.
    private static int CountValidPlayers()
    {
        int count = 0;
        foreach (var p in Utilities.GetPlayers())
        {
            if (p is { IsValid: true, IsBot: false, IsHLTV: false }
                && p.Connected == PlayerConnectedState.Connected)
            {
                count++;
            }
        }
        return count;
    }

    // Finds the map the server was launched with by reading the process command line.
    // Falls back to the map running when the plugin first loaded (not valid on hot reload,
    // since the current map may have changed since startup).
    private static string? DetectStartupCommand(bool hotReload)
    {
        var args = ReadProcessArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            string arg = args[i].ToLowerInvariant();
            string value = args[i + 1];
            if (value.StartsWith('+') || value.StartsWith('-'))
                continue;

            switch (arg)
            {
                case "+map":
                    return $"changelevel {value}";
                case "+host_workshop_map":
                    return $"host_workshop_map {value}";
            }
        }

        if (!hotReload && !string.IsNullOrEmpty(Server.MapName))
            return $"changelevel {Server.MapName}";

        return null;
    }

    // With "+host_workshop_map <id> +map <empty>" the engine starts the "+map" map first and the
    // workshop map once it is downloaded.
    private static string? DetectPlaceholderMap(string? startupCommand)
    {
        if (startupCommand == null || !startupCommand.StartsWith("host_workshop_map ", StringComparison.OrdinalIgnoreCase))
            return null;

        var args = ReadProcessArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("+map", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private bool IsStartupMapCandidate(string? mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName) || mapName.StartsWith('<'))
            return false;
        return _placeholderMapName == null || !mapName.Equals(_placeholderMapName, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ReadProcessArgs()
    {
        try
        {
            // The CLR is hosted inside cs2, so read the real process args rather than the host's.
            if (OperatingSystem.IsLinux() && File.Exists("/proc/self/cmdline"))
                return File.ReadAllText("/proc/self/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);

            return Environment.CommandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    // Some workshop maps pack a second world inside the map vpk (a 3D skybox, maps/<name>_skybox.vpk),
    // visible only while the map is mounted. "host_workshop_map <id>" for the map that is already
    // loaded then starts '<name>_skybox', which is gone once the old map is unmounted: "Failed to
    // mount world vpk file", NETWORK_DISCONNECT_CLIENT_NO_MAP, and the server is left without a map.
    private bool IsUnsafeWorkshopReload(string command, out string nested)
    {
        nested = "";
        if (!command.StartsWith("host_workshop_map ", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            string current = Server.MapName;
            if (string.IsNullOrWhiteSpace(current) || _startupMapName == null
                || !current.Equals(_startupMapName, StringComparison.OrdinalIgnoreCase))
                return false;
            nested = current + "_skybox";
            if (!Server.IsMapValid(nested))
                return false;
            // MultiAddonManager with mm_fix_nested_map_reload points the engine's request back at
            // the loaded map, so the reload is safe there.
            return ConVar.Find("mm_fix_nested_map_reload")?.GetPrimitiveValue<bool>() != true;
        }
        catch
        {
            return false;
        }
    }

    private void ChangeMap()
    {
        string? command = _startupCommand;
        if (command == null && !string.IsNullOrEmpty(Server.MapName))
            command = $"changelevel {Server.MapName}";

        if (command == null)
        {
            Logger.LogWarning("Server empty but no startup or current map known. Nothing to change to.");
            return;
        }

        if (IsUnsafeWorkshopReload(command, out string nested))
        {
            Logger.LogInformation(
                "Server empty for {Minutes} min, but the startup workshop map is already loaded and '{Command}' would start its nested map '{Nested}' and leave the server without a map. Staying on the current map.",
                Config.EmptyMinutesBeforeChange, command, nested);
            return;
        }

        Logger.LogInformation("Server empty for {Minutes} min — running '{Command}'.",
            Config.EmptyMinutesBeforeChange, command);

        // Changing level while a GOTV demo is being written can crash the server during
        // shutdown of the old map. Stop the recording first and give it time to flush.
        if (Config.StopTvRecordBeforeChange)
            Server.ExecuteCommand("tv_stoprecord");

        if (Config.ChangeDelaySeconds <= 0.0f)
        {
            Server.ExecuteCommand(command);
            return;
        }

        _changePending = true;
        AddTimer(Config.ChangeDelaySeconds, () =>
        {
            _changePending = false;

            // Someone joined during the delay -> abort.
            if (CountValidPlayers() > 0)
            {
                Logger.LogInformation("Player joined before map change — aborted.");
                return;
            }

            Server.ExecuteCommand(command);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }
}
