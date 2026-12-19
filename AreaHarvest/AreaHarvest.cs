using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace AreaHarvest;

[BepInPlugin(PluginGUID, PluginName, PluginVersion)]
internal class AreaHarvest : BaseUnityPlugin
{
    public const string PluginGUID = "orax.AreaHarvest";
    public const string PluginName = "AreaHarvest";
    public const string PluginVersion = "0.1.0";

    internal static ManualLogSource Log;
    internal static ConfigEntry<bool> Enable;
    internal static ConfigEntry<float> Radius;
    internal static ConfigEntry<bool> DebugLogs;
    internal static AreaHarvest Instance;

    // Writes a diagnostic message to the log only when the DebugLogs option is enabled.
    internal static void LogDebug(string message)
    {
        if (DebugLogs != null && DebugLogs.Value)
        {
            Log.LogInfo(message);
        }
    }

    private Harmony _harmony;

    private void Awake()
    {
        Log = base.Logger;
        Log.LogInfo("AreaHarvest has landed");

        Enable = Config.Bind(
            "General",
            "Enable",
            true,
            "Harvests everything of the same type in the radius at once. Disable to get the vanilla behaviour back without uninstalling."
        );

        Radius = Config.Bind(
            "General",
            "Radius",
            5f,
            new ConfigDescription(
                "Radius in metres around the object under the cursor in which everything of the same type is picked up as well.",
                new AcceptableValueRange<float>(0.1f, 100f)
            )
        );

        DebugLogs = Config.Bind(
            "General",
            "DebugLogs",
            false,
            "Writes detailed harvest diagnostics to the BepInEx log. Enable only to troubleshoot."
        );

        Instance = this;

        _harmony = new Harmony(PluginGUID);
        _harmony.PatchAll();
    }

    private void OnDestroy()
    {
        PlayerInteractPatch.Reset();
        _harmony?.UnpatchSelf();
    }
}
