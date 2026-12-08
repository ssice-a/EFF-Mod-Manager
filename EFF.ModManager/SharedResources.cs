using System.IO;
using System.Text.Json;

namespace EffModManager;

internal sealed record SharedResourceSettings(string Format, string ResourceRoot, string IndexWorkspace = "", string AnimeStudio = "");

internal static class SharedResources
{
    private const string Format = "EFF_SHARED_RESOURCES/1";
    internal static string MetadataRoot => Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EFF", "Resources");
    internal static string SettingsPath => Path.Combine(MetadataRoot, "settings.json");
    internal static string ResourceRoot
    {
        get
        {
            if (Environment.GetEnvironmentVariable("EFF_RESOURCE_ROOT") is { Length: > 0 } configured)
                return Path.GetFullPath(configured);
            try
            {
                var settings = JsonSerializer.Deserialize<SharedResourceSettings>(File.ReadAllText(SettingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (settings?.Format == Format && !string.IsNullOrWhiteSpace(settings.ResourceRoot))
                    return Path.GetFullPath(settings.ResourceRoot);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            return string.Empty;
        }
    }

    internal static string IndexWorkspace
    {
        get
        {
            try
            {
                var settings = JsonSerializer.Deserialize<SharedResourceSettings>(File.ReadAllText(SettingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (settings?.Format == Format && !string.IsNullOrWhiteSpace(settings.IndexWorkspace))
                    return Path.GetFullPath(settings.IndexWorkspace);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            return string.Empty;
        }
    }

    private static SharedResourceSettings? ReadSettings()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<SharedResourceSettings>(File.ReadAllText(SettingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return settings?.Format == Format ? settings : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static void SetResourceRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择资源根目录。", nameof(path));
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(MetadataRoot);
        var settings = ReadSettings() ?? new SharedResourceSettings(Format, path, IndexWorkspace);
        var temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings with { ResourceRoot = path },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            File.Move(temp, SettingsPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static void SetIndexWorkspace(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择完整索引工作区。", nameof(path));
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(MetadataRoot);
        var settings = ReadSettings() ?? new SharedResourceSettings(Format, ResourceRoot);
        var temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings with { IndexWorkspace = path },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            File.Move(temp, SettingsPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
