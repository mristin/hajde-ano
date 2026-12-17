using System.Text.Json;
using System.Text.Json.Serialization;

namespace HajdeAno.Core.Storage;

/// <summary>Application settings, stored as JSON in the data directory.</summary>
public sealed class AppSettings
{
    public const string FileName = "settings.json";

    /// <summary>CPU threads; 0 means automatic.</summary>
    public int Threads { get; set; }

    public bool StrictMode { get; set; } = true;

    public bool SecondPass { get; set; } = true;

    /// <summary>Disabled categories (all others are enabled).</summary>
    public List<Category> DisabledCategories { get; set; } = [];

    /// <summary>Most recently opened session folders, most recent first.</summary>
    public List<string> RecentSessions { get; set; } = [];

    public const int MaxRecentSessions = 15;

    /// <summary>Put <paramref name="directory"/> at the top of the recent sessions.</summary>
    public void AddRecentSession(string directory)
    {
        var full = Path.GetFullPath(directory);
        RemoveRecentSession(full);
        RecentSessions.Insert(0, full);
        if (RecentSessions.Count > MaxRecentSessions)
        {
            RecentSessions.RemoveRange(MaxRecentSessions, RecentSessions.Count - MaxRecentSessions);
        }
    }

    public void RemoveRecentSession(string directory)
    {
        var full = Path.GetFullPath(directory);
        RecentSessions.RemoveAll(d => string.Equals(d, full, StringComparison.Ordinal));
    }

    public AnonymizationOptions ToOptions() =>
        new()
        {
            StrictMode = StrictMode,
            SecondPass = SecondPass,
            EnabledCategories = new HashSet<Category>(
                Categories.All.Where(c => !DisabledCategories.Contains(c))
            ),
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    public static AppSettings Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions)
                ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.Write(
            Path.Combine(directory, FileName),
            JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions),
            ownerOnly: true
        );
    }
}

/// <summary>Well-known local paths.</summary>
public static class AppPaths
{
    public const string DataDirEnvVar = "HAJDE_ANO_DATA_DIR";

    /// <summary>Directory for the settings and the list of recent sessions (overridable for tests).</summary>
    public static string DataDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrEmpty(overridden))
        {
            return overridden;
        }

        return Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolderOption.Create
            ),
            "HajdeAno"
        );
    }
}
