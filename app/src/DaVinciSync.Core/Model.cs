using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DaVinciSync.Core;

public enum ScheduleKind { Off, EveryNHours, Daily, Weekdays }

public sealed class Schedule
{
    public ScheduleKind Kind { get; set; } = ScheduleKind.Off;
    public int EveryHours { get; set; }
    public string Time { get; set; } = "";           // "HH:mm"
    public List<DayOfWeek> Weekdays { get; set; } = new();

    public Schedule Clone() => new() { Kind = Kind, EveryHours = EveryHours, Time = Time, Weekdays = new(Weekdays) };
}

public enum SourceKind { Folder, File }

public sealed class Source
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Папка копируется в назначение в папку со своим именем,
    /// отдельный файл — прямо в корень назначения.</summary>
    public SourceKind Kind { get; set; } = SourceKind.Folder;

    /// <summary>Имя папки, под которым источник попадает в назначение.</summary>
    [JsonIgnore]
    public string FolderName
    {
        get
        {
            var p = Path.TrimEnd('\\', '/');
            var name = System.IO.Path.GetFileName(p);
            if (string.IsNullOrEmpty(name))
                name = p.Replace(":", "").Replace("\\", "").Replace("/", "");
            return string.IsNullOrEmpty(name) ? "root" : name;
        }
    }
}

public enum DestKind { Local, Yandex, OneDrive, GoogleDrive }

public sealed class Destination
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public DestKind Kind { get; set; } = DestKind.Local;
    public bool Enabled { get; set; } = true;
    /// <summary>Аккаунт облака (логин); у локальной папки — пусто.</summary>
    public string Account { get; set; } = "";
}

public sealed class Project
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<Source> Sources { get; set; } = new();
    public List<Destination> Destinations { get; set; } = new();
    public Schedule Schedule { get; set; } = new();

    /// <summary>Копия проекта: источники копируются, назначения очищаются
    /// (двум проектам нельзя писать в одну папку).</summary>
    public Project Duplicate(string newName) => new()
    {
        Name = newName,
        Enabled = Enabled,
        Sources = Sources.Select(s => new Source { Path = s.Path, Enabled = s.Enabled, Kind = s.Kind }).ToList(),
        Destinations = new(),
        Schedule = Schedule.Clone(),
    };
}

/// <summary>Что делать при закрытии главного окна крестиком.</summary>
public enum CloseAction { Ask, Tray, Exit }

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; }
    public CloseAction CloseAction { get; set; } = CloseAction.Ask;
    /// <summary>Последнее положение флажка «Сворачивать в трей» в вопросе при закрытии.</summary>
    public bool CloseToTray { get; set; } = true;
    public List<Project> Projects { get; set; } = new();
}

/// <summary>Хранение настроек: JSON, атомарная запись, резервная копия.</summary>
public static class SettingsStore
{
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Save(string path, AppSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, settings, Options);
            fs.Flush(true);
        }
        if (File.Exists(path))
            File.Copy(path, path + ".bak", overwrite: true);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Читает настройки; если основной файл испорчен — резервную копию.</summary>
    public static AppSettings Load(string path)
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(candidate), Options);
                if (s != null) return s;
            }
            catch (JsonException) { }
            catch (IOException) { }
        }
        return new AppSettings();
    }
}
