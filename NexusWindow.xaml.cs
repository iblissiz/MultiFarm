using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using MultiFarm.Core;

namespace MultiFarm;

public class NexusRow : Observable
{
    public NexusRow(NexusMod mod, string? installedVersion, string? folder, bool inTarget, bool hasTarget)
    {
        Mod = mod;
        Update(installedVersion, folder, inTarget, hasTarget);
    }

    /// <summary>Updates the install state in place (keeps scroll position and thumbnails).</summary>
    public void Update(string? installedVersion, string? folder, bool inTarget, bool hasTarget)
    {
        InstalledVersion = installedVersion;
        Folder = folder;
        InTarget = inTarget;
        HasTarget = hasTarget;
        foreach (var p in new[] { nameof(InstalledVersion), nameof(Folder), nameof(InTarget), nameof(HasTarget), nameof(ActionText),
                     nameof(ActionIcon), nameof(ActionEnabled), nameof(HasBadge), nameof(UpdateAvailable), nameof(Badge) })
            Raise(p);
    }

    public bool HasTarget { get; private set; }

    /// <summary>Label of the main button: İndir / Güncelle / Pakete ekle / Kurulu.</summary>
    public string ActionText =>
        InstalledVersion == null ? "İndir" :
        UpdateAvailable ? "Güncelle" :
        HasTarget && !InTarget ? "Pakete ekle" : "Kurulu";
    public string ActionIcon =>
        InstalledVersion == null ? "" : UpdateAvailable ? "" : HasTarget && !InTarget ? "" : "";
    public bool ActionEnabled => ActionText != "Kurulu";
    public NexusMod Mod { get; }
    public string? InstalledVersion { get; private set; }
    /// <summary>Library folder holding this mod, if installed on this PC.</summary>
    public string? Folder { get; private set; }
    /// <summary>Already enabled in the target instance (mod pack).</summary>
    public bool InTarget { get; private set; }
    public bool HasBadge => InstalledVersion != null;
    public bool UpdateAvailable => InstalledVersion != null && Mod.Version != "" &&
        NexusFile.CompareVersions(Mod.Version, InstalledVersion) > 0;
    public string Badge =>
        UpdateAvailable ? $"Güncelleme ({InstalledVersion} → {Mod.Version})" + (InTarget ? " • bu pakette" : "") :
        InTarget ? "✓ Bu pakette" : "Bilgisayarda kurulu";
}

/// <summary>A downloadable file with the action that applies to it for the current pack.</summary>
public class FileRow
{
    public FileRow(NexusFile file, NexusRow row)
    {
        File = file;
        Row = row;
        var installed = row.InstalledVersion;
        if (installed != null && NexusFile.CompareVersions(file.Version, installed) == 0)
            Action = row.HasTarget && !row.InTarget ? "Pakete ekle" : "Kurulu";
        else if (installed != null && (file.IsMain || file.Category == "OLD_VERSION"))
            Action = NexusFile.CompareVersions(file.Version, installed) > 0 ? "Güncelle" : "Bu sürüme geç";
        else
            Action = "İndir";
    }
    public NexusFile File { get; }
    public NexusRow Row { get; }
    public string Action { get; }
    public string Icon => Action switch
    {
        "Kurulu" => "\uE73E",
        "Pakete ekle" => "\uE710",
        "Güncelle" => "\uE777",
        "Bu sürüme geç" => "\uE81C",
        _ => "\uE896"
    };
}

public partial class NexusWindow : Window
{
    private readonly MainWindow _main;
    private readonly ObservableCollection<NexusRow> _results = new();
    private Instance? _target;
    private int _offset;
    private int _total;
    private bool _busy;
    private int _searchVersion;
    private Dictionary<int, string> _installed = new();
    private Dictionary<int, string> _installedFolder = new();
    private HashSet<string> _targetMods = new(StringComparer.OrdinalIgnoreCase);

    public NexusWindow(MainWindow main, Instance? target)
    {
        InitializeComponent();
        _main = main;
        ResultList.ItemsSource = _results;
        SetTarget(target);
        Loaded += async (_, _) =>
        {
            UpdateKeyState();
            if (_results.Count == 0) await Search(reset: true);
        };
    }

    public void SetTarget(Instance? target)
    {
        var changed = _target?.Id != target?.Id;
        _target = target;
        TargetText.Text = target?.Name ?? "(sadece kütüphane)";
        if (changed && IsLoaded) RefreshRows();
    }

    /// <summary>Re-evaluates the installed / in-pack badges of the current results.</summary>
    private void RefreshRows()
    {
        RefreshInstalled();
        foreach (var r in _results)
        {
            var fresh = Row(r.Mod);
            r.Update(fresh.InstalledVersion, fresh.Folder, fresh.InTarget, fresh.HasTarget);
        }
        if (Selected is { } sel) UpdateDetailsFor(sel);
    }

    private void UpdateKeyState()
    {
        KeyButton.Visibility = Nexus.HasKey ? Visibility.Collapsed : Visibility.Visible;
        if (!Nexus.HasKey && !_busy)
            StatusText.Text = "Göz atmak için anahtar gerekmez. İndirmek için Nexus API anahtarınızı girin (ücretsiz).";
    }

    /// <summary>nexus mod id → installed version, from UpdateKeys in the library.</summary>
    private void RefreshInstalled()
    {
        _installed = new();
        _installedFolder = new();
        foreach (var f in Store.ScanLibrary())
            foreach (var m in f.Manifests)
                if (Nexus.IdFromUpdateKeys(m.UpdateKeys) is { } id && !_installed.ContainsKey(id))
                {
                    _installed[id] = m.Version;
                    _installedFolder[id] = f.FolderName;
                }
        _targetMods = _target == null
            ? new(StringComparer.OrdinalIgnoreCase)
            : Store.GetInstanceMods(_target).Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private NexusRow Row(NexusMod m)
    {
        var folder = _installedFolder.TryGetValue(m.ModId, out var f) ? f : null;
        return new(m, _installed.TryGetValue(m.ModId, out var v) ? v : null, folder, folder != null && _targetMods.Contains(folder), _target != null);
    }

    // ───────────────────────── search ─────────────────────────

    private Nexus.SortBy CurrentSort =>
        SortEndorse.IsChecked == true ? Nexus.SortBy.Endorsements :
        SortUpdated.IsChecked == true ? Nexus.SortBy.Updated :
        SortCreated.IsChecked == true ? Nexus.SortBy.Created : Nexus.SortBy.Downloads;

    private async Task Search(bool reset)
    {
        var version = ++_searchVersion;
        if (reset)
        {
            _offset = 0;
            _results.Clear();
            RefreshInstalled();
        }
        ResultTitle.Text = "Aranıyor…";
        MoreButton.IsEnabled = false;
        try
        {
            var (mods, total) = await Nexus.SearchAsync(SearchBox.Text, CurrentSort, _offset);
            if (version != _searchVersion) return;
            _total = total;
            _offset += mods.Count;
            foreach (var m in mods) _results.Add(Row(m));
            var q = SearchBox.Text.Trim();
            ResultTitle.Text = (q == "" ? "Stardew Valley modları" : $"\"{q}\" için sonuçlar") + $"  —  {total:N0} mod";
            MoreButton.Visibility = _offset < _total ? Visibility.Visible : Visibility.Collapsed;
            if (reset && _results.Count > 0) ResultList.ScrollIntoView(_results[0]);
        }
        catch (Exception ex)
        {
            ResultTitle.Text = "Arama başarısız: " + ex.Message;
        }
        finally { MoreButton.IsEnabled = true; }
    }

    /// <summary>Shows a specific set of mods (e.g. missing dependencies or updates).</summary>
    public async Task ShowMods(IEnumerable<int> ids, string title)
    {
        var version = ++_searchVersion;
        RefreshInstalled();
        _results.Clear();
        MoreButton.Visibility = Visibility.Collapsed;
        ResultTitle.Text = "Yükleniyor…";
        try
        {
            var idList = ids.ToList();
            var mods = await Nexus.GetModsAsync(idList);
            if (version != _searchVersion) return;
            foreach (var m in mods.OrderBy(m => idList.IndexOf(m.ModId))) _results.Add(Row(m));
            ResultTitle.Text = title;
            if (_results.Count > 0) ResultList.SelectedIndex = 0;
        }
        catch (Exception ex) { ResultTitle.Text = "Yüklenemedi: " + ex.Message; }
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await Search(true);
    private async void More_Click(object sender, RoutedEventArgs e) => await Search(false);

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await Search(true);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        SearchHint.Visibility = SearchBox.Text == "" ? Visibility.Visible : Visibility.Collapsed;

    private async void Sort_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) await Search(true);
    }

    // ───────────────────────── details ─────────────────────────

    private NexusRow? Selected => ResultList.SelectedItem as NexusRow;

    private async void ResultList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = Selected;
        Details.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        NoDetails.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        if (row == null) return;

        var m = row.Mod;
        DetailName.Text = m.Name;
        DetailMeta.Text = $"{m.Author}  •  v{m.Version}\n{m.Stats}";
        DetailSummary.Text = m.Summary;
        try { DetailImage.Source = m.PictureUrl != null ? new BitmapImage(new Uri(m.PictureUrl)) : null; }
        catch { DetailImage.Source = null; }

        UpdateDetailsFor(row);
        await Task.CompletedTask;
    }

    /// <summary>Install-state parts of the details panel (status line, buttons, file actions).</summary>
    private async void UpdateDetailsFor(NexusRow row)
    {
        DetailInstalled.Text = row.InstalledVersion == null ? "" :
            (row.InTarget ? $"✓ Bu pakette (v{row.InstalledVersion})" : $"Bilgisayarda kurulu (v{row.InstalledVersion}) — indirmeden pakete eklenebilir") +
            (row.UpdateAvailable ? $"\nGüncelleme mevcut: v{row.Mod.Version}" : "");
        AddExistingButton.Visibility = row.Folder != null && !row.InTarget && _target != null ? Visibility.Visible : Visibility.Collapsed;
        await LoadFiles(row);
    }

    private async void ShowOld_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row) await LoadFiles(row);
    }

    private async Task LoadFiles(NexusRow row)
    {
        FileList.ItemsSource = null;
        FilesLoading.Text = "Dosyalar yükleniyor…";
        FilesLoading.Visibility = Visibility.Visible;
        try
        {
            var files = await Nexus.GetFilesAsync(row.Mod.ModId, ShowOldBox.IsChecked == true);
            if (Selected != row) return;
            FileList.ItemsSource = files.Select(f => new FileRow(f, row)).ToList();
            FilesLoading.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            FilesLoading.Text = "İndirilebilir dosya yok.";
        }
        catch (Exception ex)
        {
            FilesLoading.Text = "Dosyalar alınamadı: " + ex.Message;
        }
    }

    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } r) FileUtil.OpenUrl(r.Mod.Url);
    }

    // ───────────────────────── download ─────────────────────────

    private bool EnsureKey()
    {
        if (Nexus.HasKey) return true;
        if (MessageBox.Show(this, "İndirmek için Nexus API anahtarı gerekiyor (ücretsiz hesapla alınır).\n\nŞimdi girmek ister misiniz?",
                "API anahtarı", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            Key_Click(this, new RoutedEventArgs());
        return Nexus.HasKey;
    }

    /// <summary>"İndir / Güncelle / Pakete ekle / Kurulu" on a file in the details panel.</summary>
    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileRow fr }) return;
        await DoFileAction(fr.Row, fr.File, fr.Action);
    }

    /// <summary>Main button on a result row.</summary>
    private async void RowAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NexusRow row }) return;
        ResultList.SelectedItem = row;
        switch (row.ActionText)
        {
            case "Kurulu":
                StatusText.Text = $"{row.Mod.Name} zaten bu pakette ve güncel (v{row.InstalledVersion}). Farklı sürüm için ▾ okunu kullanın.";
                return;
            case "Pakete ekle":
                await AddExisting(row);
                return;
        }
        if (_busy) { MessageBox.Show(this, "Bir indirme zaten sürüyor.", "Nexus"); return; }
        if (!EnsureKey()) return;
        StatusText.Text = "Dosya bulunuyor…";
        try
        {
            var files = await Nexus.GetFilesAsync(row.Mod.ModId);
            var main = files.Where(f => f.IsMain).ToList();
            var file = main.FirstOrDefault(f => NexusFile.CompareVersions(f.Version, row.Mod.Version) == 0)
                       ?? main.OrderByDescending(f => f.Date).FirstOrDefault()
                       ?? files.FirstOrDefault();
            if (file == null) { StatusText.Text = "İndirilebilir dosya bulunamadı."; return; }
            if (main.Count > 1)
                StatusText.Text = $"Bu modun {main.Count} ana dosyası var; '{file.Name}' indiriliyor. Başka bir varyant için ▾ okunu kullanın.";
            await RunInstall(row.Mod.ModId, file.FileId, null, row.Mod.Name);
        }
        catch (Exception ex) { StatusText.Text = "Hata: " + ex.Message; }
    }

    /// <summary>The ▾ next to a result: pick any version (including old ones).</summary>
    private async void Versions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: NexusRow row } btn) return;
        ResultList.SelectedItem = row;
        var menu = new ContextMenu { PlacementTarget = btn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "Sürümler yükleniyor…", IsEnabled = false });
        btn.ContextMenu = menu;
        menu.IsOpen = true;
        try
        {
            var files = (await Nexus.GetFilesAsync(row.Mod.ModId, includeOld: true)).OrderByDescending(f => f.Date).ToList();
            menu.Items.Clear();
            if (files.Count == 0) menu.Items.Add(new MenuItem { Header = "Dosya yok", IsEnabled = false });
            foreach (var f in files)
            {
                var fr = new FileRow(f, row);
                var mark = fr.Action switch { "Kurulu" => "   ✓ kurulu", "Pakete ekle" => "   ✓ bilgisayarda", _ => "" };
                var item = new MenuItem
                {
                    Header = $"v{f.Version}   {f.Name}   ({f.CategoryText}, {f.Date:dd.MM.yyyy}, {f.SizeText}){mark}",
                    Tag = fr.Icon
                };
                item.Click += async (_, _) => await DoFileAction(row, f, fr.Action);
                menu.Items.Add(item);
            }
        }
        catch (Exception ex)
        {
            menu.Items.Clear();
            menu.Items.Add(new MenuItem { Header = "Sürümler alınamadı: " + ex.Message, IsEnabled = false });
        }
    }

    private async Task DoFileAction(NexusRow row, NexusFile file, string action)
    {
        if (action == "Kurulu")
        {
            StatusText.Text = $"{file.Name} v{file.Version} zaten kurulu ve bu pakette.";
            return;
        }
        if (action == "Pakete ekle")
        {
            await AddExisting(row);
            return;
        }
        if (_busy) { MessageBox.Show(this, "Bir indirme zaten sürüyor.", "Nexus"); return; }
        if (action == "Bu sürüme geç" &&
            MessageBox.Show(this, $"{row.Mod.Name} v{row.InstalledVersion} yerine v{file.Version} kurulsun mu?\n\n" +
                                  "Bu, modu kullanan tüm paketleri etkiler. config.json ayarlarınız korunur.",
                "Sürüm değiştir", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (!EnsureKey()) return;
        await RunInstall(row.Mod.ModId, file.FileId, null, row.Mod.Name);
    }

    private async void AddExisting_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { Folder: not null } row) await AddExisting(row);
    }

    /// <summary>Mod is already on this PC: enable it in the pack (with its dependencies) without downloading.</summary>
    private async Task AddExisting(NexusRow row)
    {
        if (_target == null || row.Folder == null) return;
        try
        {
            var target = _target;
            var missing = await Task.Run(() =>
            {
                Store.SetModEnabled(target, row.Folder, true);
                return ModAnalysis.FixDependencies(target, Store.ScanLibrary());
            });
            await AfterInstall(new ModInstaller.Result(new() { row.Folder }, new(), missing), row.Mod.Name, alreadyInstalled: true);
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            MessageBox.Show(this, ex.Message, "Eklenemedi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public enum Outcome { Installed, Skipped, Failed, CancelAll }

    private bool _batch;
    private readonly List<string> _batchMissing = new();

    /// <summary>Downloads and installs. On free accounts, shows the Nexus page in-app so the user can press "Slow download".</summary>
    public async Task<Outcome> RunInstall(int modId, int fileId, NxmLink? link, string displayName, string? caption = null)
    {
        _busy = true;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        ModInstaller.Result? result = null;
        NexusBrowserWindow? browser = null;
        var failed = false;
        void Status(string s) => Dispatcher.BeginInvoke(() => StatusText.Text = (caption != null ? caption + "  —  " : "") + s);
        try
        {
            result = await ModInstaller.InstallNexusFileAsync(modId, fileId, link, _target, Status,
                p => Dispatcher.BeginInvoke(() => Progress.Value = p));
        }
        catch (NexusException ex) when (ex.PremiumRequired && link == null)
        {
            // Free account: Nexus only hands out the file after "Slow download" is pressed on its page.
            Status("Nexus sayfası açıldı — \"Slow download\" düğmesine basın.");
            browser = new NexusBrowserWindow(modId, fileId, displayName, caption, _batch) { Owner = this };
            browser.ShowDialog();
        }
        catch (NexusException ex) when (ex.KeyMissing)
        {
            MessageBox.Show(this, ex.Message, "Nexus", MessageBoxButton.OK, MessageBoxImage.Warning);
            Key_Click(this, new RoutedEventArgs());
            return Outcome.CancelAll;
        }
        catch (Exception ex)
        {
            failed = true;
            Status("İndirme başarısız: " + ex.Message);
            App.LogError(ex);
            if (!_batch) MessageBox.Show(this, ex.Message, "İndirme başarısız", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            Progress.Visibility = Visibility.Collapsed;
        }

        if (browser?.Link is { } captured)
            return await RunInstall(captured.ModId, captured.FileId, captured, displayName, caption);
        if (browser?.DownloadedFile is { } file)
        {
            try { result = await ModInstaller.InstallFileAsync(file, _target, Status); }
            catch (Exception ex)
            {
                failed = true;
                App.LogError(ex);
                if (!_batch) MessageBox.Show(this, ex.Message, "Kurulum başarısız", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { try { FileUtil.SafeDelete(Path.GetDirectoryName(file)!); } catch { } }
        }
        else if (browser != null)
        {
            Status("Atlandı.");
            return browser.CancelAll ? Outcome.CancelAll : Outcome.Skipped;
        }

        if (result == null) return failed ? Outcome.Failed : Outcome.Skipped;
        await AfterInstall(result, displayName);
        return result.Imported.Count > 0 ? Outcome.Installed : Outcome.Failed;
    }

    /// <summary>Installs several Nexus mods one after another (used by "update all").</summary>
    public async Task<string> InstallQueue(IReadOnlyList<(int ModId, string Name, string? WantedVersion)> items)
    {
        _batch = true;
        _batchMissing.Clear();
        var installed = new List<string>();
        var skipped = new List<string>();
        var failedList = new List<string>();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var (modId, name, wanted) = items[i];
                var caption = $"Güncelleme {i + 1}/{items.Count}: {name}";
                StatusText.Text = caption + "  —  dosya bulunuyor…";
                NexusFile? file = null;
                try
                {
                    var files = await Nexus.GetFilesAsync(modId);
                    var main = files.Where(f => f.IsMain).ToList();
                    file = main.FirstOrDefault(f => wanted != null && f.Version.TrimStart('v') == wanted.TrimStart('v'))
                           ?? main.OrderByDescending(f => f.Date).FirstOrDefault()
                           ?? files.FirstOrDefault();
                }
                catch (Exception ex) { App.LogError(ex); }
                if (file == null) { failedList.Add(name + " (dosya bulunamadı)"); continue; }

                var outcome = await RunInstall(modId, file.FileId, null, name, caption);
                if (outcome == Outcome.Installed) installed.Add(name);
                else if (outcome == Outcome.Failed) failedList.Add(name);
                else if (outcome == Outcome.CancelAll) { skipped.AddRange(items.Skip(i).Select(x => x.Name)); break; }
                else skipped.Add(name);
            }
        }
        finally { _batch = false; }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Güncellendi ({installed.Count}): " + (installed.Count > 0 ? string.Join(", ", installed) : "-"));
        if (skipped.Count > 0) sb.AppendLine($"\nAtlandı ({skipped.Count}): " + string.Join(", ", skipped));
        if (failedList.Count > 0) sb.AppendLine($"\nBaşarısız ({failedList.Count}): " + string.Join(", ", failedList));
        if (_batchMissing.Count > 0) sb.AppendLine("\nYeni gereken bağımlılıklar: " + string.Join(", ", _batchMissing.Distinct()));
        StatusText.Text = $"Toplu güncelleme bitti: {installed.Count} güncellendi, {skipped.Count} atlandı, {failedList.Count} başarısız.";
        return sb.ToString();
    }

    private async Task AfterInstall(ModInstaller.Result result, string displayName, bool alreadyInstalled = false)
    {
        _main.AfterModsInstalled(_target);
        RefreshRows();

        if (result.Imported.Count == 0)
        {
            StatusText.Text = "Kurulamadı.";
            if (!_batch)
                MessageBox.Show(this, string.Join("\n", result.Errors.DefaultIfEmpty("Arşivde SMAPI modu bulunamadı.")),
                    "Kurulum", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StatusText.Text = alreadyInstalled
            ? $"✓ {displayName} bilgisayarda zaten vardı — indirilmeden '{_target?.Name}' paketine eklendi."
            : $"✓ {displayName} kuruldu" + (_target != null ? $" ve '{_target.Name}' paketine eklendi." : ".");
        if (result.MissingDependencies.Count == 0) return;
        if (_batch) { _batchMissing.AddRange(result.MissingDependencies); return; }

        // Missing dependencies → find them on Nexus.
        Dictionary<string, int> ids;
        try { ids = await Nexus.NexusIdsForUniqueIdsAsync(result.MissingDependencies); }
        catch { ids = new(); }
        var unknown = result.MissingDependencies.Where(d => !ids.ContainsKey(d)).ToList();
        var msg = $"{displayName} şu modlara ihtiyaç duyuyor ama kütüphanede yoklar:\n\n" + string.Join("\n", result.MissingDependencies.Select(d => "• " + d));
        if (ids.Count > 0)
        {
            msg += "\n\nBunları şimdi listeleyeyim mi? (Her birini 'İndir' ile kurabilirsiniz.)";
            if (MessageBox.Show(this, msg, "Eksik bağımlılıklar", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                await ShowMods(ids.Values, "Eksik bağımlılıklar");
        }
        else
        {
            MessageBox.Show(this, msg + "\n\nNexus'ta otomatik bulunamadı; mod sayfasındaki 'Requirements' bölümüne bakın.",
                "Eksik bağımlılıklar", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        if (unknown.Count > 0 && ids.Count > 0)
            StatusText.Text += $"  (Nexus'ta bulunamayan: {string.Join(", ", unknown)})";
    }

    private void Key_Click(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow { Owner = this };
        w.ShowDialog();
        UpdateKeyState();
    }
}
