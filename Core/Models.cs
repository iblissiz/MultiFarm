using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace MultiFarm.Core;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public class AppConfig
{
    public string GamePath { get; set; } = "";
    public string LibraryPath { get; set; } = "";
    public bool CloseOnLaunch { get; set; }
    public bool LegacyImportOffered { get; set; }
    public string? LastInstance { get; set; }
    /// <summary>DPAPI-protected (current Windows user), base64.</summary>
    public string NexusApiKey { get; set; } = "";
}

public class InstanceData
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#5DAE48";
    public string Group { get; set; } = "";
    public string Notes { get; set; } = "";
    public bool UseSmapi { get; set; } = true;
    public string ExtraArgs { get; set; } = "";
    public long PlaySeconds { get; set; }
    public DateTime? LastPlayed { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;
}

public class Instance : Observable
{
    public Instance(string id, string dir, InstanceData data)
    {
        Id = id;
        Dir = dir;
        Data = data;
    }

    public string Id { get; }
    public string Dir { get; }
    public InstanceData Data { get; }
    public string ModsDir => Path.Combine(Dir, "Mods");
    public string LogsDir => Path.Combine(Dir, "logs");
    public string DataFile => Path.Combine(Dir, "instance.json");

    public string Name
    {
        get => Data.Name;
        set { Data.Name = value; Raise(); Raise(nameof(Initial)); }
    }

    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[..1].ToUpperInvariant();

    public string ColorHex
    {
        get => Data.Color;
        set { Data.Color = value; Raise(); Raise(nameof(Brush)); }
    }

    public Brush Brush
    {
        get
        {
            try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(Data.Color)); }
            catch { return Brushes.SeaGreen; }
        }
    }

    public string Group
    {
        get => Data.Group;
        set { Data.Group = value?.Trim() ?? ""; Raise(); Raise(nameof(GroupName)); }
    }

    public string GroupName => string.IsNullOrWhiteSpace(Data.Group) ? "Gruplanmamış" : Data.Group;

    private int _modCount;
    public int ModCount
    {
        get => _modCount;
        set { if (Set(ref _modCount, value)) Raise(nameof(Subtitle)); }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set { if (Set(ref _isRunning, value)) Raise(nameof(Subtitle)); }
    }

    public string Subtitle => IsRunning ? "▶ Çalışıyor" : $"{ModCount} mod";

    public string PlayTimeText => FormatDuration(Data.PlaySeconds);

    public string LastPlayedText => Data.LastPlayed is { } d ? d.ToString("dd.MM.yyyy HH:mm") : "Hiç";

    public void RefreshAll()
    {
        Raise(nameof(Name)); Raise(nameof(Initial)); Raise(nameof(ColorHex)); Raise(nameof(Brush));
        Raise(nameof(Group)); Raise(nameof(GroupName)); Raise(nameof(PlayTimeText)); Raise(nameof(LastPlayedText));
        Raise(nameof(Subtitle));
    }

    public static string FormatDuration(long seconds)
    {
        if (seconds < 60) return seconds == 0 ? "0 dk" : "< 1 dk";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} sa {t.Minutes} dk" : $"{t.Minutes} dk";
    }
}

public record Dependency(string UniqueId, bool Required);

public class Manifest
{
    public string Dir { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string UniqueId { get; init; } = "";
    public string? ContentPackFor { get; init; }
    public List<Dependency> Dependencies { get; init; } = new();
    public List<string> UpdateKeys { get; init; } = new();
}

/// <summary>A top-level mod folder (may contain several SMAPI mods, e.g. SVE).</summary>
public class ModFolder
{
    public string FolderName { get; init; } = "";
    public string FullPath { get; init; } = "";
    public List<Manifest> Manifests { get; init; } = new();

    public string DisplayName => Manifests.Count == 1 ? Manifests[0].Name : FolderName;
    public string Version => Manifests.Count switch
    {
        0 => "?",
        1 => Manifests[0].Version,
        _ => Manifests[0].Version + " …"
    };
    public string Author => string.Join(", ", Manifests.Select(m => m.Author).Where(a => a != "").Distinct());
}

public class ModRow : Observable
{
    private readonly Action<ModRow, bool> _onToggle;

    public ModRow(ModFolder mod, bool enabled, bool isLocal, Action<ModRow, bool> onToggle)
    {
        Mod = mod;
        _isEnabled = enabled;
        IsLocal = isLocal;
        _onToggle = onToggle;
    }

    public ModFolder Mod { get; }
    public bool IsLocal { get; }
    public string Name => Mod.DisplayName + (Mod.Manifests.Count > 1 ? $"  ({Mod.Manifests.Count} alt mod)" : "");
    public string Version => Mod.Version;
    public string Author => Mod.Author;

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            Raise();
            _onToggle(this, value);
        }
    }

    public void SetEnabledSilently(bool value) { _isEnabled = value; Raise(nameof(IsEnabled)); }

    private string _status = "";
    public string Status { get => _status; set => Set(ref _status, value); }

    private string _statusKind = "";
    /// <summary>"", "warn", "error", "update"</summary>
    public string StatusKind { get => _statusKind; set => Set(ref _statusKind, value); }

    public string? UpdateUrl { get; set; }
    public string? UpdateVersion { get; set; }

    public string Details
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            foreach (var m in Mod.Manifests)
            {
                sb.AppendLine($"{m.Name}  v{m.Version}  —  {m.Author}");
                sb.AppendLine($"ID: {m.UniqueId}");
                if (m.ContentPackFor != null) sb.AppendLine($"İçerik paketi: {m.ContentPackFor}");
                var deps = m.Dependencies.Select(d => d.UniqueId + (d.Required ? "" : " (opsiyonel)")).ToList();
                if (deps.Count > 0) sb.AppendLine("Bağımlılıklar: " + string.Join(", ", deps));
                if (m.Description != "") sb.AppendLine(m.Description);
                sb.AppendLine();
            }
            if (Mod.Manifests.Count == 0) sb.AppendLine("manifest.json bulunamadı — SMAPI bu klasörü yükleyemeyebilir.");
            if (UpdateVersion != null) sb.AppendLine($"Güncelleme mevcut: {UpdateVersion}");
            sb.AppendLine("Klasör: " + Mod.FullPath);
            return sb.ToString().TrimEnd();
        }
    }

    public void RaiseDetails() => Raise(nameof(Details));
}
