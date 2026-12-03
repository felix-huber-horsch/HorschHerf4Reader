using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HorschHerf4Reader.Settings;

/// <summary>
/// Two layers of settings:
///  * appsettings.json next to the exe – the defaults for everyone (e.g. the database path), edited by hand;
///  * %APPDATA%\HorschHerf4Reader\settings.json – per-user choices made in the app (theme, own database),
///    which override the defaults.
/// </summary>
public static class AppSettings
{
    public static string AppSettingsPath { get; } = Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public static string UserSettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HorschHerf4Reader", "settings.json");

    private const string FallbackDatabasePath = @"%APPDATA%\HorschHerf4Reader\evaluations.db";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Database path from appsettings.json (expanded), or the built-in fallback.</summary>
    public static string DefaultDatabasePath
    {
        get
        {
            string? configured = null;
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(AppSettingsPath), documentOptions: JsonOptions);
                configured = root?["Database"]?["Path"]?.GetValue<string>();
            }
            catch { /* missing or broken appsettings.json → fallback */ }
            return ExpandPath(string.IsNullOrWhiteSpace(configured) ? FallbackDatabasePath : configured);
        }
    }

    /// <summary>The user's own database choice, or null when the default from appsettings.json applies.</summary>
    public static string? UserDatabasePath
    {
        get => ReadUser("databasePath") is { Length: > 0 } p ? ExpandPath(p) : null;
        set => WriteUser("databasePath", value);
    }

    /// <summary>The database actually used.</summary>
    public static string DatabasePath => UserDatabasePath ?? DefaultDatabasePath;

    public static string? Theme
    {
        get => ReadUser("theme");
        set => WriteUser("theme", value);
    }

    public static string ExpandPath(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path));
    }

    private static JsonObject LoadUser()
    {
        try { return JsonNode.Parse(File.ReadAllText(UserSettingsPath), documentOptions: JsonOptions) as JsonObject ?? []; }
        catch { return []; }
    }

    private static string? ReadUser(string key) =>
        LoadUser()[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static void WriteUser(string key, string? value)
    {
        var obj = LoadUser();
        if (value is null) obj.Remove(key); else obj[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);
        File.WriteAllText(UserSettingsPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
