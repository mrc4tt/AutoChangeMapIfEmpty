# Changelog

## 1.1.2
- A loaded workshop startup map with a nested skybox map is reloaded again when MultiAddonManager's `mm_fix_nested_map_reload` is on (it redirects the engine's request back to the loaded map). Without that fix the plugin still stays on the current map.

## 1.1.1
- A workshop startup map that is already loaded and has a nested skybox map (`maps/<name>_skybox.vpk` inside the map vpk) is no longer reloaded. `host_workshop_map <id>` for the loaded map made the engine start `<name>_skybox`, which failed with "Failed to mount world vpk file" and left the server without a map.
- The placeholder map of a `+host_workshop_map <id> +map <empty>` launch is not taken for the startup map.

## 1.1.0
- First release from the mrc4tt/AutoChangeMapIfEmpty repo.
- Reloads the map the server was started with (`+map` / `+host_workshop_map`) instead of a random map pool.
- Built against CounterStrikeSharp 1.0.407 (mrc4tt/CounterStrikeSharp).
