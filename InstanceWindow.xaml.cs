using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MultiFarm.Core;

namespace MultiFarm;

public enum InstancePage { Mods, Logs, Notes, Settings }

public partial class InstanceWindow : Window
{
    private record LogEntry(string Title, string Path, bool IsLatest);

    private readonly Instance _inst;
    private readonly MainWindow _main;
    private readonly ObservableCollection<ModRow> _rows = new();
    private readonly ICollectionView _view;
    private List<ModFolder> _library = new();
    private readonly Dictionary<string, UpdateChecker.Update> _updates = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private long _lastLogLength = -1;
    private bool _loadingSettings;

    public InstanceWindow(Instance inst, MainWindow main, InstancePage page)
    {
        InitializeComponent();
        _inst = inst;
        _main = main;
        DataContext = inst;
        Title = $"{inst.Name} — Instance düzenle";

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        ModList.ItemsSource = _view;

        ColorList.ItemsSource = Store.Colors;
        LoadSettings();

        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragOver += OnDragEnter;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnDrop;
        Closing += (_, _) => { SaveSettings(); _logTimer.Stop(); };
        _logTimer.Tick += (_, _) => PollLog();

        ReloadMods();
        ShowPage(page);
    }

    // ───────────────────────── navigation ─────────────────────────

    public void ShowPage(InstancePage page)
    {
        (page switch
        {
            InstancePage.Logs => NavLogs,
            InstancePage.Notes => NavNotes,
            InstancePage.Settings => NavSettings,
            _ => NavMods
        }).IsChecked = true;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (ModsPage == null) return; // during InitializeComponent
        SaveSettings();
        ModsPage.Visibility = NavMods.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = NavLogs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NotesPage.Visibility = NavNotes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavLogs.IsChecked == true) { LoadLogList(); _logTimer.Start(); }
        else _logTimer.Stop();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => FileUtil.OpenFolder(_inst.Dir);

    // ───────────────────────── mods ─────────────────────────

    public void ReloadMods()
    {
        var selected = (ModList.SelectedItem as ModRow)?.Mod.FolderName;
        _library = Store.ScanLibrary();
        var state = Store.GetInstanceMods(_inst);
        var rows = new List<ModRow>();
        var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in Store.ScanLocalMods(_inst))
        {
            localNames.Add(local.FolderName);
            rows.Add(new ModRow(local, state.TryGetValue(local.FolderName, out var on) && on, true, OnToggle));
        }
        foreach (var m in _library.Where(m => !localNames.Contains(m.FolderName)))
            rows.Add(new ModRow(m, state.TryGetValue(m.FolderName, out var on) && on, false, OnToggle));

        _rows.Clear();
        foreach (var r in rows.OrderBy(r => r.Mod.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            ApplyUpdate(r);
            _rows.Add(r);
        }
        _view.Refresh();
        Analyze();
        ModList.SelectedItem = _rows.FirstOrDefault(r => r.Mod.FolderName == selected);
    }

    private void ApplyUpdate(ModRow r)
    {
        var m = r.Mod.Manifests.FirstOrDefault(x => _updates.ContainsKey(x.UniqueId));
        if (m == null) { r.UpdateVersion = null; r.UpdateUrl = null; return; }
        r.UpdateVersion = _updates[m.UniqueId].Version;
        r.UpdateUrl = _updates[m.UniqueId].Url;
    }

    private string NameOf(string uniqueId) => ModAnalysis.Provider(uniqueId, _library)?.DisplayName ?? uniqueId;

    /// <summary>Recomputes per-row status (missing deps, duplicates, updates).</summary>
    private void Analyze()
    {
        var enabled = _rows.Where(r => r.IsEnabled).Select(r => r.Mod).ToList();
        var missing = ModAnalysis.MissingDependencies(enabled);
        var dups = ModAnalysis.DuplicateIds(enabled);

        // which disabled mods are needed by enabled ones
        var neededBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, ids) in missing)
            foreach (var id in ids)
            {
                if (!neededBy.TryGetValue(id, out var l)) neededBy[id] = l = new();
                l.Add(folder.DisplayName);
            }

        int problems = 0;
        foreach (var r in _rows)
        {
            string status = "", kind = "";
            if (r.Mod.Manifests.Count == 0)
            {
                status = "SMAPI modu değil (manifest.json yok)"; kind = r.IsEnabled ? "error" : "";
            }
            else if (r.IsEnabled && missing.TryGetValue(r.Mod, out var miss))
            {
                var avail = miss.Where(id => ModAnalysis.Provider(id, _library) != null).ToList();
                status = "Eksik: " + string.Join(", ", miss.Select(NameOf));
                if (avail.Count < miss.Count) status += " (kütüphanede yok)";
                kind = "error";
            }
            else if (r.IsEnabled && r.Mod.Manifests.Any(m => dups.Contains(m.UniqueId)))
            {
                status = "Aynı mod iki kez etkin"; kind = "error";
            }
            else if (!r.IsEnabled && r.Mod.Manifests.Select(m => m.UniqueId).FirstOrDefault(neededBy.ContainsKey) is { } needId)
            {
                status = "Gerekli: " + string.Join(", ", neededBy[needId].Distinct().Take(3)); kind = "warn";
            }
            else if (r.UpdateVersion != null)
            {
                status = $"Güncelleme var: {r.UpdateVersion}"; kind = "update";
            }
            else if (r.IsEnabled && _updates.Count > 0 && r.Mod.Manifests.Any(m => m.UpdateKeys.Count > 0))
            {
                status = "Güncel"; kind = "ok";
            }
            r.Status = status;
            r.StatusKind = kind;
            if (kind is "error" or "warn") problems++;
            r.RaiseDetails();
        }

        var enabledCount = _rows.Count(r => r.IsEnabled);
        CountText.Text = $"Bu pakette {enabledCount} mod  •  kütüphanede {_rows.Count}";
        FilterOn.Content = $"Bu pakette ({enabledCount})";
        FilterOff.Content = $"Kütüphaneden ekle ({_rows.Count - enabledCount})";
        UpdateEmptyState();
        FilterProblems.Content = problems > 0 ? $"Sorunlu ({problems})" : "Sorunlu";
        UpdateDetails();
    }

    private void OnToggle(ModRow row, bool enabled)
    {
        try
        {
            Store.SetModEnabled(_inst, row.Mod.FolderName, enabled);
        }
        catch (Exception ex)
        {
            row.SetEnabledSilently(!enabled);
            MessageBox.Show(this, ex.Message, "Değiştirilemedi", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        InfoText.Text = "";
        if (enabled) AutoEnableDependencies(row);
        Analyze();
        _main.InstanceChanged(_inst);
    }

    /// <summary>When a mod is turned on, also turn on its required mods if they are in the library.</summary>
    private void AutoEnableDependencies(ModRow row)
    {
        var added = new List<string>();
        var queue = new Queue<ModFolder>(new[] { row.Mod });
        while (queue.Count > 0)
        {
            var folder = queue.Dequeue();
            var enabledIds = _rows.Where(r => r.IsEnabled).SelectMany(r => r.Mod.Manifests).Select(m => m.UniqueId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var needed = folder.Manifests
                .SelectMany(m => m.Dependencies.Where(d => d.Required).Select(d => d.UniqueId)
                    .Concat(m.ContentPackFor != null ? new[] { m.ContentPackFor } : Array.Empty<string>()))
                .Where(id => !enabledIds.Contains(id));
            foreach (var id in needed)
            {
                var target = _rows.FirstOrDefault(r => !r.IsEnabled &&
                    r.Mod.Manifests.Any(m => m.UniqueId.Equals(id, StringComparison.OrdinalIgnoreCase)));
                if (target == null) continue;
                try
                {
                    Store.SetModEnabled(_inst, target.Mod.FolderName, true);
                    target.SetEnabledSilently(true);
                    added.Add(target.Mod.DisplayName);
                    queue.Enqueue(target.Mod);
                }
                catch { }
            }
        }
        if (added.Count > 0) InfoText.Text = "Bağımlılık olarak açıldı: " + string.Join(", ", added);
    }

    private void SetMany(IEnumerable<ModRow> rows, bool value)
    {
        var errors = new List<string>();
        foreach (var r in rows.Where(r => r.IsEnabled != value).ToList())
        {
            try
            {
                Store.SetModEnabled(_inst, r.Mod.FolderName, value);
                r.SetEnabledSilently(value);
            }
            catch (Exception ex) { errors.Add($"{r.Mod.DisplayName}: {ex.Message}"); }
        }
        Analyze();
        _main.InstanceChanged(_inst);
        if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors), "Bazı modlar değiştirilemedi");
    }

    private bool FilterRow(object o)
    {
        if (o is not ModRow r) return false;
        var q = ModSearch?.Text ?? "";
        if (q != "" &&
            !r.Mod.DisplayName.Contains(q, StringComparison.CurrentCultureIgnoreCase) &&
            !r.Mod.FolderName.Contains(q, StringComparison.CurrentCultureIgnoreCase) &&
            !r.Author.Contains(q, StringComparison.CurrentCultureIgnoreCase) &&
            !r.Mod.Manifests.Any(m => m.UniqueId.Contains(q, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (FilterOn?.IsChecked == true) return r.IsEnabled;
        if (FilterOff?.IsChecked == true) return !r.IsEnabled;
        if (FilterProblems?.IsChecked == true) return r.StatusKind is "error" or "warn" or "update";
        return true;
    }

    private void ModSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        ModSearchHint.Visibility = ModSearch.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        _view?.Refresh();
        UpdateEmptyState();
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        _view?.Refresh();
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_view == null || EmptyMods == null) return;
        var empty = !_view.Cast<object>().Any();
        EmptyMods.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;
        if (ModSearch.Text != "") { EmptyTitle.Text = "Eşleşen mod yok"; EmptyHint.Text = "Aramayı değiştirin ya da Nexus'ta arayın"; }
        else if (FilterOff.IsChecked == true) { EmptyTitle.Text = "Eklenecek mod yok"; EmptyHint.Text = "Kütüphanedeki tüm modlar zaten bu pakette"; }
        else if (FilterProblems.IsChecked == true) { EmptyTitle.Text = "Sorun yok"; EmptyHint.Text = "Bu paketteki modların bağımlılıkları tamam"; }
        else { EmptyTitle.Text = "Bu pakette mod yok"; EmptyHint.Text = "'Nexus'tan İndir' ile mod ekleyin ya da 'Kütüphaneden ekle' sekmesinden seçin"; }
    }

    private void ModList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateDetails();

    private void UpdateDetails()
    {
        var count = ModList.SelectedItems.Count;
        if (ModList.SelectedItem is not ModRow r)
        {
            DetailsBox.Text = "Ayrıntıları görmek için bir mod seçin. Boşluk tuşu seçili modları açar/kapatır; Ctrl/Shift ile çoklu seçim yapılabilir.";
            UpdatePageButton.Visibility = Visibility.Collapsed;
            return;
        }
        DetailsBox.Text = count > 1 ? $"{count} mod seçili.\n\n" + r.Details : r.Details;
        UpdatePageButton.Visibility = r.UpdateUrl != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ModList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && ModList.SelectedItems.Count > 0 && e.OriginalSource is not CheckBox)
        {
            var sel = ModList.SelectedItems.Cast<ModRow>().ToList();
            SetMany(sel, !sel.All(r => r.IsEnabled));
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && ModList.SelectedItems.Count > 0)
        {
            DeleteMod_Click(sender, e);
            e.Handled = true;
        }
    }

    private void ModList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<CheckBox>(d) != null) return;
        if (ModList.SelectedItem is ModRow r) r.IsEnabled = !r.IsEnabled;
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        return d as T;
    }

    private void EnableAll_Click(object sender, RoutedEventArgs e) => SetMany(_view.Cast<ModRow>(), true);

    private void DisableAll_Click(object sender, RoutedEventArgs e) => SetMany(_view.Cast<ModRow>(), false);

    private void Refresh_Click(object sender, RoutedEventArgs e) => ReloadMods();

    private async void FixDeps_Click(object sender, RoutedEventArgs e)
    {
        var added = new List<string>();
        var notFound = ModAnalysis.FixDependencies(_inst, _library, added);
        ReloadMods();
        _main.InstanceChanged(_inst);
        var msg = added.Count > 0 ? "Etkinleştirildi: " + string.Join(", ", added) : "Kütüphanede etkinleştirilecek bağımlılık yok.";
        if (notFound.Count == 0)
        {
            MessageBox.Show(this, msg, "Bağımlılıklar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Dictionary<string, int> ids;
        try { ids = await Nexus.NexusIdsForUniqueIdsAsync(notFound); }
        catch { ids = new(); }
        msg += "\n\nKütüphanede olmayanlar:\n" + string.Join("\n", notFound.Select(id => "• " + id + (ids.ContainsKey(id) ? "" : "  (Nexus'ta bulunamadı)")));
        if (ids.Count > 0)
        {
            msg += "\n\nBunları Nexus'ta açayım mı? 'İndir' ile bu instance'a kurulurlar.";
            if (MessageBox.Show(this, msg, "Bağımlılıklar", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _main.OpenNexusWithMods(_inst, ids.Values, "Eksik bağımlılıklar");
        }
        else MessageBox.Show(this, msg, "Bağımlılıklar", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ModFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ModList.SelectedItem is ModRow r) FileUtil.OpenFolder(r.Mod.FullPath);
    }

    private void UpdatePage_Click(object sender, RoutedEventArgs e)
    {
        if (ModList.SelectedItem is not ModRow { UpdateUrl: { } url } r) return;
        var nexusId = r.Mod.Manifests.Select(m => Nexus.IdFromUpdateKeys(m.UpdateKeys)).FirstOrDefault(id => id != null);
        if (nexusId != null && url.Contains("nexusmods.com", StringComparison.OrdinalIgnoreCase))
            _main.OpenNexusWithMods(_inst, new[] { nexusId.Value }, $"Güncelleme: {r.Mod.DisplayName}");
        else
            FileUtil.OpenUrl(url);
    }

    private void DeleteMod_Click(object sender, RoutedEventArgs e)
    {
        var sel = ModList.SelectedItems.Cast<ModRow>().ToList();
        if (sel.Count == 0) return;
        var names = string.Join("\n", sel.Take(10).Select(r => "• " + r.Mod.DisplayName)) + (sel.Count > 10 ? $"\n… +{sel.Count - 10}" : "");
        var lib = sel.Any(r => !r.IsLocal);
        if (MessageBox.Show(this,
                $"Şu modlar diskten silinsin mi?\n\n{names}\n\n" +
                (lib ? "Kütüphanedeki modlar TÜM instance'lardan kaldırılır. " : "") + "Bu işlem geri alınamaz.",
                "Modları sil", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var r in sel)
            {
                if (r.IsLocal) FileUtil.SafeDelete(r.Mod.FullPath);
                else Store.DeleteLibraryMod(r.Mod.FolderName);
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error); }
        ReloadMods();
        _main.Reload();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await RunUpdateCheck(showErrors: true);

    private async Task<bool> RunUpdateCheck(bool showErrors)
    {
        UpdateButton.IsEnabled = false;
        UpdateAllButton.IsEnabled = false;
        var oldContent = UpdateButton.Content;
        UpdateButton.Content = "Denetleniyor…";
        try
        {
            var manifests = _rows.SelectMany(r => r.Mod.Manifests).ToList();
            var result = await UpdateChecker.CheckAsync(manifests);
            _updates.Clear();
            foreach (var (k, v) in result) _updates[k] = v;
            foreach (var r in _rows) ApplyUpdate(r);
            Analyze();
            var n = _rows.Count(r => r.UpdateVersion != null);
            InfoText.Text = n == 0 ? "Tüm modlar güncel." : $"{n} mod için güncelleme var — 'Tümünü güncelle' ile kurabilirsiniz.";
            return true;
        }
        catch (Exception ex)
        {
            if (showErrors) MessageBox.Show(this, "Güncelleme denetimi başarısız: " + ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            UpdateButton.Content = oldContent;
            UpdateButton.IsEnabled = true;
            UpdateAllButton.IsEnabled = true;
        }
    }

    private async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (!Nexus.HasKey)
        {
            MessageBox.Show(this, "Güncellemeleri indirmek için Ayarlar'dan Nexus API anahtarını girin.", "Nexus", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_updates.Count == 0 && !await RunUpdateCheck(showErrors: true)) return;

        var pending = _rows.Where(r => r.UpdateVersion != null).ToList();
        if (pending.Count == 0)
        {
            MessageBox.Show(this, "Tüm modlar güncel. 🎉", "Güncelleme", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var queue = new List<(int ModId, string Name, string? WantedVersion)>();
        var manual = new List<ModRow>();
        foreach (var r in pending)
        {
            var id = r.Mod.Manifests.Select(m => Nexus.IdFromUpdateKeys(m.UpdateKeys)).FirstOrDefault(x => x != null);
            if (id != null && r.UpdateUrl?.Contains("nexusmods.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (queue.All(q => q.ModId != id.Value)) queue.Add((id.Value, r.Mod.DisplayName, r.UpdateVersion));
            }
            else manual.Add(r);
        }

        var msg = queue.Count > 0
            ? $"{queue.Count} mod Nexus'tan güncellenecek:\n" + string.Join("\n", queue.Take(15).Select(q => "• " + q.Name)) +
              (queue.Count > 15 ? $"\n… +{queue.Count - 15}" : "") +
              "\n\nconfig.json ayarlarınız korunur; güncelleme bu modu kullanan tüm instance'lara uygulanır." +
              "\n\nPremium değilseniz her mod için açılan sayfada yalnızca \"Slow download\"a basmanız yeterli; sonrakine kendisi geçer."
            : "Nexus'tan otomatik güncellenebilecek mod yok.";
        if (manual.Count > 0)
            msg += "\n\nNexus dışı (elle güncellenecek): " + string.Join(", ", manual.Select(m => m.Mod.DisplayName));
        if (queue.Count == 0)
        {
            MessageBox.Show(this, msg, "Güncelleme", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, msg + "\n\nBaşlatılsın mı?", "Tümünü güncelle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        UpdateAllButton.IsEnabled = false;
        try
        {
            var nexus = await _main.OpenNexusReady(_inst);
            var summary = await nexus.InstallQueue(queue);
            ReloadMods();
            await RunUpdateCheck(showErrors: false);
            Activate();
            if (manual.Count > 0)
                summary += "\nElle güncellenecek: " + string.Join(", ", manual.Select(m => m.Mod.DisplayName)) +
                           " (seçip 'Güncellemeyi indir'e basın).";
            MessageBox.Show(this, summary, "Toplu güncelleme", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { UpdateAllButton.IsEnabled = true; }
    }

    private async void AddMod_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Mod arşivi (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", Multiselect = true, Title = "Mod ekle" };
        if (dlg.ShowDialog(this) == true) await ImportAndEnable(dlg.FileNames);
    }

    private void Nexus_Click(object sender, RoutedEventArgs e) => _main.OpenNexus(_inst);

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; return; }
        e.Effects = DragDropEffects.Copy;
        DropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await ImportAndEnable(files);
    }

    private async Task ImportAndEnable(string[] files)
    {
        BusyOverlay.Visibility = Visibility.Visible;
        BusyText.Text = "Modlar içe aktarılıyor…";
        Store.ImportResult result;
        try
        {
            result = await Task.Run(() =>
            {
                var r = Store.ImportMods(files);
                foreach (var name in r.Imported) Store.SetModEnabled(_inst, name, true);
                return r;
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally { BusyOverlay.Visibility = Visibility.Collapsed; }

        ReloadMods();
        _main.InstanceChanged(_inst);
        if (result.Imported.Count > 0)
        {
            // pull in dependencies of the new mods too
            foreach (var r in _rows.Where(r => result.Imported.Contains(r.Mod.FolderName, StringComparer.OrdinalIgnoreCase)).ToList())
                AutoEnableDependencies(r);
            Analyze();
            _main.InstanceChanged(_inst);
            InfoText.Text = "Eklendi: " + string.Join(", ", result.Imported);
        }
        if (result.Errors.Count > 0 || result.Imported.Count == 0)
            MessageBox.Show(this, result.Errors.Count > 0 ? string.Join("\n", result.Errors) : "Hiç mod eklenmedi.",
                "Mod ekle", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ───────────────────────── logs ─────────────────────────

    private void LoadLogList()
    {
        var entries = new List<LogEntry> { new("● Güncel oturum", GameLocator.SmapiLogFile, true) };
        if (Directory.Exists(_inst.LogsDir))
            foreach (var f in Directory.GetFiles(_inst.LogsDir, "*.txt").OrderByDescending(f => f))
            {
                var n = Path.GetFileNameWithoutExtension(f);
                var title = DateTime.TryParseExact(n, "yyyy-MM-dd_HH-mm-ss", null, System.Globalization.DateTimeStyles.None, out var d)
                    ? d.ToString("dd.MM.yyyy  HH:mm") : n;
                entries.Add(new LogEntry(title, f, false));
            }
        var prev = (LogList.SelectedItem as LogEntry)?.Path;
        LogList.ItemsSource = entries;
        LogList.SelectedItem = entries.FirstOrDefault(x => x.Path == prev) ?? entries[0];
    }

    private void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _lastLogLength = -1;
        ShowLog();
    }

    private void ShowLog()
    {
        if (LogList.SelectedItem is not LogEntry entry) return;
        if (!File.Exists(entry.Path))
        {
            LogBox.Text = entry.IsLatest
                ? "Henüz SMAPI logu yok. Oyunu bir kez başlattığınızda burada görünecek.\n\n(Bu log tüm instance'lar için ortaktır; oyun kapanınca bu instance'ın log arşivine kopyalanır.)"
                : "Log dosyası bulunamadı.";
            return;
        }
        string text;
        try
        {
            using var fs = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            text = sr.ReadToEnd();
            _lastLogLength = fs.Length;
        }
        catch (Exception ex) { LogBox.Text = "Log okunamadı: " + ex.Message; return; }

        if (ErrorsOnly.IsChecked == true) text = FilterErrors(text);
        LogBox.Text = text;
        if (AutoScroll.IsChecked == true)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => LogBox.ScrollToEnd());
    }

    /// <summary>Keeps ERROR/WARN lines plus their continuation lines (stack traces).</summary>
    private static string FilterErrors(string text)
    {
        var sb = new StringBuilder();
        bool keep = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('['))
                keep = line.Contains(" ERROR ", StringComparison.Ordinal) || line.Contains(" WARN ", StringComparison.Ordinal) ||
                       line.Contains(" ALERT ", StringComparison.Ordinal);
            if (keep) sb.Append(line).Append('\n');
        }
        return sb.Length == 0 ? "Hata veya uyarı yok. 🎉" : sb.ToString();
    }

    private void PollLog()
    {
        if (LogList.SelectedItem is not LogEntry { IsLatest: true } entry) return;
        try
        {
            var len = File.Exists(entry.Path) ? new FileInfo(entry.Path).Length : 0;
            if (len != _lastLogLength) ShowLog();
        }
        catch { }
    }

    private void ErrorsOnly_Click(object sender, RoutedEventArgs e) => ShowLog();
    private void RefreshLogs_Click(object sender, RoutedEventArgs e) { LoadLogList(); ShowLog(); }
    private void LogFolder_Click(object sender, RoutedEventArgs e) => FileUtil.OpenFolder(_inst.LogsDir);

    private string RawLog()
    {
        if (LogList.SelectedItem is not LogEntry entry || !File.Exists(entry.Path)) return "";
        using var fs = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(fs).ReadToEnd();
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        var t = LogBox.SelectedText != "" ? LogBox.SelectedText : LogBox.Text;
        if (t != "") Clipboard.SetText(t);
    }

    private void ShareLog_Click(object sender, RoutedEventArgs e)
    {
        var log = RawLog();
        if (log == "") return;
        Clipboard.SetText(log);
        FileUtil.OpenUrl("https://smapi.io/log");
        MessageBox.Show(this, "Log panoya kopyalandı. Açılan sayfaya yapıştırıp (Ctrl+V) 'Save & parse' deyin.", "Log paylaş");
    }

    // ───────────────────────── notes & settings ─────────────────────────

    private void LoadSettings()
    {
        _loadingSettings = true;
        NameBox.Text = _inst.Name;
        GroupBox.Text = _inst.Group;
        UseSmapiBox.IsChecked = _inst.Data.UseSmapi;
        ArgsBox.Text = _inst.Data.ExtraArgs;
        DirBox.Text = _inst.Dir;
        NotesBox.Text = _inst.Data.Notes;
        _loadingSettings = false;
    }

    private void SaveSettings()
    {
        if (_loadingSettings || NameBox == null) return;
        var changed = false;
        var name = NameBox.Text.Trim();
        if (name != "" && name != _inst.Name) { _inst.Name = name; Title = $"{name} — Instance düzenle"; changed = true; }
        if (GroupBox.Text.Trim() != _inst.Group) { _inst.Group = GroupBox.Text; changed = true; }
        if ((UseSmapiBox.IsChecked == true) != _inst.Data.UseSmapi) { _inst.Data.UseSmapi = UseSmapiBox.IsChecked == true; changed = true; }
        if (ArgsBox.Text.Trim() != _inst.Data.ExtraArgs) { _inst.Data.ExtraArgs = ArgsBox.Text.Trim(); changed = true; }
        if (NotesBox.Text != _inst.Data.Notes) { _inst.Data.Notes = NotesBox.Text; changed = true; }
        if (!changed) return;
        Store.SaveInstance(_inst);
        _main.InstanceChanged(_inst);
    }

    private void SettingsChanged(object sender, RoutedEventArgs e) => SaveSettings();

    private void Color_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string hex })
        {
            _inst.ColorHex = hex;
            Store.SaveInstance(_inst);
            _main.InstanceChanged(_inst);
        }
    }
}
