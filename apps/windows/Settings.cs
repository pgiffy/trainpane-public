using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Trainpane;

/// <summary>
/// The Windows stand-in for UserDefaults: one JSON file of keyed values in the config
/// folder, written whenever a value changes. Keys match the macOS app's, so the two apps
/// describe their stored state the same way.
/// </summary>
static class Settings
{
    private static readonly string FilePath = Path.Combine(AppPaths.Config, "settings.json");
    private static readonly object Gate = new();
    private static readonly JsonObject Values = Load();

    private static JsonObject Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject stored) return stored;
        }
        catch (Exception error)
        {
            // A damaged file starts the settings over rather than stopping the app.
            SessionLog.Shared.Warn("app", $"Cannot read {FilePath}: {error.Message}");
        }
        return new JsonObject();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Config);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, Values.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("app", $"Cannot write {FilePath}: {error.Message}");
        }
    }

    public static T? Get<T>(string key)
    {
        lock (Gate)
        {
            try
            {
                return Values[key] is JsonNode node ? node.Deserialize<T>() : default;
            }
            catch
            {
                return default;
            }
        }
    }

    public static bool GetBool(string key, bool fallback = false) => Get<bool?>(key) ?? fallback;
    public static int GetInt(string key, int fallback = 0) => Get<int?>(key) ?? fallback;
    public static string GetString(string key, string fallback = "") => Get<string>(key) ?? fallback;

    public static void Set<T>(string key, T value)
    {
        lock (Gate)
        {
            Values[key] = value is null ? null : JsonSerializer.SerializeToNode(value);
            Save();
        }
    }

    public static void Remove(string key)
    {
        lock (Gate)
        {
            if (Values.Remove(key)) Save();
        }
    }
}
