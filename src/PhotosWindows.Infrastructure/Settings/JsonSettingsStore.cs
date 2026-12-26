using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;

namespace PhotosWindows.Infrastructure.Settings;

/// <summary>Stores <see cref="AppSettings"/> as JSON with atomic replace; a damaged file falls back to defaults (and is kept as *.bad).</summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly IAppPaths _paths;
    private readonly ILogger<JsonSettingsStore> _logger;
    private readonly Lock _lock = new();
    private AppSettings? _cached;
    private AppSettings? _unread;

    public JsonSettingsStore(IAppPaths paths, ILogger<JsonSettingsStore> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public AppSettings Load()
    {
        lock (_lock)
        {
            if (_cached is not null) return _cached;
            var path = _paths.SettingsFilePath;
            if (!File.Exists(path)) return _cached = new AppSettings();
            if (ReadText(path) is not { } text)
            {
                // Not remembered: the next time it is asked for may be possible, and saving starts from what the file says.
                return _unread ??= new AppSettings();
            }

            try
            {
                _cached = JsonSerializer.Deserialize<AppSettings>(text, Options) ?? new AppSettings();
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Settings file is damaged; defaults are used and the file is kept as settings.json.bad");
                KeepDamaged(path);
                _cached = new AppSettings();
            }

            return _cached;
        }
    }

    /// <summary>
    /// The text of the file, or null when it cannot be read: a backup program or an antivirus had it open just when the app
    /// started, and the app did not start. The first time it waits a little.
    /// </summary>
    private string? ReadText(string path)
    {
        for (var attempt = _unread is null ? 0 : 5; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5)
                {
                    if (_unread is null) _logger.LogWarning(ex, "The settings cannot be read now: defaults are used until they can");
                    return null;
                }

                Thread.Sleep(100);
            }
        }
    }

    private void KeepDamaged(string path)
    {
        try
        {
            File.Copy(path, path + ".bad", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The damaged settings file could not be kept");
        }
    }

    public void Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_lock)
        {
            var before = Load();
            var after = change(before);
            if (after != before) Save(after);
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            var path = _paths.SettingsFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite: true);
            _cached = settings;
        }
    }
}

/// <summary>Default per-user locations: %LOCALAPPDATA%\PhotosWindows (or the XDG equivalent on other OSes).</summary>
public sealed class DefaultAppPaths : IAppPaths
{
    public DefaultAppPaths(string? overrideRoot = null)
    {
        AppDataPath = overrideRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "PhotosWindows");
        Directory.CreateDirectory(AppDataPath);
    }

    public string AppDataPath { get; }

    public string LogsPath => Path.Combine(AppDataPath, "logs");

    public string SettingsFilePath => Path.Combine(AppDataPath, "settings.json");
}
