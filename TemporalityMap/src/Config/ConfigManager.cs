using System;
using Vintagestory.API.Common;

public static class ConfigManager
{
    public static TemporalityMapConfig ConfigInstance { get; internal set; }
    private static string configPath = "temporalityMapConfig.json";

    public static void LoadModConfig(ICoreAPI api)
    {
        try
        {
            ConfigInstance = api.LoadModConfig<TemporalityMapConfig>(configPath);
            if (ConfigInstance == null)
            {
                ConfigInstance = new TemporalityMapConfig();
            }

            api.StoreModConfig<TemporalityMapConfig>(ConfigInstance, configPath);
        }
        catch (Exception e)
        {
            api.Logger.Error("[Temporality Map] - Could not load config! Loading default settings instead.");
            api.Logger.Error(e);
            ConfigInstance = new TemporalityMapConfig();
        }
    }

    public static void SaveModConfig(ICoreAPI api)
    {
        api.StoreModConfig(ConfigInstance, configPath);
    }
}