using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using MultiFarm.Core;

namespace MultiFarm;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<Instance> _instances = new();
    private readonly Dictionary<string, Process> _running = new();
    private readonly Dictionary<string, InstanceWindow> _editors = new();
    private readonly ICollectionView _view;

    public MainWindow()
    {
        InitializeComponent();
        var cvs = (CollectionViewSource)FindResource("InstanceView");
        cvs.Source = _instances;
        _view = cvs.View;
        _view.SortDescriptions.Add(new SortDescription(nameof(Instance.GroupName), ListSortDirection.Ascending));
        _view.SortDescriptions.Add(new SortDescription(nameof(Instance.Name), ListSortDirection.Ascending));
        _view.Filter = o => o is Instance i &&
            (SearchBox.Text == "" || i.Name.Contains(SearchBox.Text, StringComparison.CurrentCultureIgnoreCase));

        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragOver += OnDragEnter;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnDrop;
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private Instance? Selected => InstanceList.SelectedItem as Instance;

    // ───────────────────────── startup / refresh ─────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Reload(Store.Config.LastInstance);

        if (!GameLocator.IsValid(Store.Config.GamePath))
        {
            MessageBox.Show(this, "Stardew Valley klasörü bulunamadı. Lütfen Ayarlar'dan seçin.", "Oyun bulunamadı",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Settings_Click(this, new RoutedEventArgs());
        }

        if (!Store.Config.LegacyImportOffered && _instances.Count == 0 && LegacyImporter.Detect() != null)
        {
            Store.Config.LegacyImportOffered = true;
            Store.SaveConfig();
            var r = MessageBox.Show(this,
                "Eski mod yöneticisinin (RWE Labs) modları ve preset'leri bulundu.\n\n" +
                "Modlar kütüphaneye kopyalanıp her preset için bir instance oluşturulsun mu?\n(Eski klasörler değiştirilmez.)",
                "İçe aktar", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) ImportLegacy_Click(this, new RoutedEventArgs());
        }
    }

    public void Reload(string? selectId = null)
    {
        selectId ??= Selected?.Id;
        // merge, so open editor windows keep pointing at the live objects
        var fresh = Store.LoadInstances();
        foreach (var gone in _instances.Where(i => fresh.All(f => f.Id != i.Id)).ToList())
            _instances.Remove(gone);
        foreach (var f in fresh)
        {
            var live = _instances.FirstOrDefault(i => i.Id == f.Id);
            if (live == null) _instances.Add(f);
            else { live.ModCount = f.ModCount; live.RefreshAll(); }
        }
        _view.Refresh();
        InstanceList.SelectedItem = _instances.FirstOrDefault(i => i.Id == selectId) ?? _instances.FirstOrDefault();
        EmptyState.Visibility = _instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyImportButton.Visibility = LegacyImporter.Detect() != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebar();
        UpdateStatus();
    }

    /// <summary>Called by the editor window when mods change.</summary>
    public void InstanceChanged(Instance inst)
    {
        var live = _instances.FirstOrDefault(i => i.Id == inst.Id);
        if (live == null) return;
        live.ModCount = Store.GetInstanceMods(live).Count(kv => kv.Value);
        live.RefreshAll();
        _view.Refresh();
        UpdateSidebar();
    }

    private void UpdateSidebar()
    {
        var inst = Selected;
        Sidebar.DataContext = inst;
        Sidebar.Visibility = inst == null ? Visibility.Collapsed : Visibility.Visible;
        NoSelection.Visibility = inst == null ? Visibility.Visible : Visibility.Collapsed;
        if (inst == null) return;
        LaunchButton.Visibility = inst.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = inst.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStatus()
    {
        var game = Store.Config.GamePath;
        StatusText.Text = GameLocator.IsValid(game)
            ? $"Stardew Valley {GameLocator.GameVersion}  •  SMAPI {GameLocator.SmapiVersion}  •  Kütüphane: {CountLibrary()} mod  •  {game}"
            : "Oyun klasörü ayarlanmadı — Ayarlar'ı açın";
        TotalPlayText.Text = "Toplam oynama: " + Instance.FormatDuration(_instances.Sum(i => i.Data.PlaySeconds));
    }

    private static int CountLibrary()
    {
        try { return Directory.GetDirectories(Store.LibraryDir).Count(d => !ModScanner.IsIgnored(d)); }
        catch { return 0; }
    }

    private void InstanceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSidebar();
        if (Selected != null) { Store.Config.LastInstance = Selected.Id; }
    }

    private void InstanceList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: Instance }) Launch_Click(sender, e);
    }

    private void InstanceList_KeyDown(object sender, KeyEventArgs e)
    {
        if (Selected == null) return;
        if (e.Key == Key.Enter) Launch_Click(sender, e);
        else if (e.Key == Key.Delete) Delete_Click(sender, e);
        else if (e.Key == Key.F2) Rename_Click(sender, e);
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
    }

    // ───────────────────────── launching ─────────────────────────

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        var inst = Selected;
        if (inst == null || inst.IsRunning) return;

        if (GameLocator.IsGameRunning() &&
            MessageBox.Show(this, "Stardew Valley zaten çalışıyor. Yine de başlatılsın mı?", "Oyun açık",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        if (inst.Data.UseSmapi)
        {
            var library = Store.ScanLibrary();
            var missing = ModAnalysis.MissingDependencies(ModAnalysis.EnabledFolders(inst, library));
            if (missing.Count > 0)
            {
                var lines = missing.Take(8).Select(kv => $"• {kv.Key.DisplayName}: {string.Join(", ", kv.Value)}");
                var r = MessageBox.Show(this,
                    "Bazı modların bağımlılıkları etkin değil:\n\n" + string.Join("\n", lines) +
                    "\n\nEvet: kütüphanede olanları etkinleştirip başlat\nHayır: olduğu gibi başlat\nİptal: vazgeç",
                    "Eksik bağımlılık", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (r == MessageBoxResult.Cancel) return;
                if (r == MessageBoxResult.Yes)
                {
                    var notFound = ModAnalysis.FixDependencies(inst, library);
                    InstanceChanged(inst);
                    if (notFound.Count > 0)
                        MessageBox.Show(this, "Kütüphanede bulunamayanlar:\n" + string.Join("\n", notFound) +
                            "\n\nBu modları indirip 'Mod Ekle' ile ekleyin.", "Bilgi", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }

        Process p;
        try { p = GameLocator.Launch(inst); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Başlatılamadı", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var started = DateTime.Now;
        _running[inst.Id] = p;
        inst.IsRunning = true;
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => Dispatcher.Invoke(() =>
        {
            _running.Remove(inst.Id);
            var live = _instances.FirstOrDefault(i => i.Id == inst.Id) ?? inst;
            live.Data.PlaySeconds += (long)(DateTime.Now - started).TotalSeconds;
            live.Data.LastPlayed = started;
            live.IsRunning = false;
            Store.SaveInstance(live);
            GameLocator.ArchiveLog(live);
            live.RefreshAll();
            UpdateSidebar();
            UpdateStatus();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        });
        UpdateSidebar();
        if (Store.Config.CloseOnLaunch) WindowState = WindowState.Minimized;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        var inst = Selected;
        if (inst == null || !_running.TryGetValue(inst.Id, out var p)) return;
        if (MessageBox.Show(this, "Oyun zorla kapatılsın mı? Kaydedilmemiş ilerleme kaybolur.", "Oyunu kapat",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { p.Kill(true); } catch { }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        Store.SaveConfig();
        if (_running.Count > 0 &&
            MessageBox.Show(this, "Oyun hâlâ çalışıyor. Launcher kapanırsa bu oturumun oynama süresi kaydedilmez. Kapatılsın mı?",
                "Çıkış", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        foreach (var w in _editors.Values.ToList()) w.Close();
    }

    // ───────────────────────── instance actions ─────────────────────────

    private void AddInstance_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, "Yeni instance", "Instance adı:", "Yeni Instance");
        if (string.IsNullOrWhiteSpace(name)) return;
        var inst = Store.CreateInstance(name.Trim());
        Reload(inst.Id);
        OpenEditor(inst, InstancePage.Mods);
    }

    private void Edit_Click(object sender, RoutedEventArgs e) { if (Selected is { } i) OpenEditor(i, InstancePage.Mods); }
    private void Logs_Click(object sender, RoutedEventArgs e) { if (Selected is { } i) OpenEditor(i, InstancePage.Logs); }

    private void OpenEditor(Instance inst, InstancePage page)
    {
        if (_editors.TryGetValue(inst.Id, out var w))
        {
            w.ShowPage(page);
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            return;
        }
        w = new InstanceWindow(inst, this, page) { Owner = this };
        _editors[inst.Id] = w;
        w.Closed += (_, _) => { _editors.Remove(inst.Id); InstanceChanged(inst); UpdateStatus(); };
        w.Show();
    }

    private void OpenInstanceFolder_Click(object sender, RoutedEventArgs e) { if (Selected is { } i) FileUtil.OpenFolder(i.Dir); }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } src) return;
        var name = InputDialog.Ask(this, "Instance kopyala", "Yeni instance adı:", src.Name + " (kopya)");
        if (string.IsNullOrWhiteSpace(name)) return;
        var inst = Store.CopyInstance(src, name.Trim());
        Reload(inst.Id);
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } inst) return;
        var name = InputDialog.Ask(this, "Yeniden adlandır", "Yeni ad:", inst.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        inst.Name = name.Trim();
        Store.SaveInstance(inst);
        _view.Refresh();
        UpdateSidebar();
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } inst) return;
        var groups = _instances.Select(i => i.Group).Where(g => g != "").Distinct().ToList();
        var hint = groups.Count > 0 ? $"Mevcut gruplar: {string.Join(", ", groups)}\n" : "";
        var g = InputDialog.Ask(this, "Grup", hint + "Grup adı (boş = gruplanmamış):", inst.Group);
        if (g == null) return;
        inst.Group = g;
        Store.SaveInstance(inst);
        _view.Refresh();
        UpdateSidebar();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } inst) return;
        if (inst.IsRunning) { MessageBox.Show(this, "Çalışan bir instance silinemez.", "Sil"); return; }
        if (MessageBox.Show(this,
                $"'{inst.Name}' silinsin mi?\n\nKütüphanedeki modlar ve oyun kayıtların silinmez; sadece bu instance'ın mod listesi, logları ve yerel modları silinir.",
                "Instance sil", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (_editors.TryGetValue(inst.Id, out var w)) w.Close();
        Store.DeleteInstance(inst);
        Reload();
    }

    // ───────────────────────── toolbar ─────────────────────────

    private void Folders_Click(object sender, RoutedEventArgs e)
    {
        FoldersButton.ContextMenu.PlacementTarget = FoldersButton;
        FoldersButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        FoldersButton.ContextMenu.IsOpen = true;
    }

    private void OpenInstancesFolder_Click(object sender, RoutedEventArgs e) => FileUtil.OpenFolder(Store.InstancesDir);
    private void OpenLibraryFolder_Click(object sender, RoutedEventArgs e) => FileUtil.OpenFolder(Store.LibraryDir);
    private void OpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (GameLocator.IsValid(Store.Config.GamePath)) FileUtil.OpenFolder(Store.Config.GamePath);
    }
    private void OpenSavesFolder_Click(object sender, RoutedEventArgs e) => FileUtil.OpenFolder(GameLocator.SavesDir);

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow { Owner = this };
        if (w.ShowDialog() == true) Reload();
        else UpdateStatus();
    }

    public async void ImportLegacy_Click(object sender, RoutedEventArgs e)
    {
        var src = LegacyImporter.Detect();
        if (src == null)
        {
            MessageBox.Show(this, "Eski mod yöneticisine ait klasör bulunamadı.", "İçe aktar");
            return;
        }
        var msg = await RunBusy(report => LegacyImporter.Run(src, report));
        Reload();
        if (msg != null) MessageBox.Show(this, msg, "İçe aktarma tamamlandı", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void AddModToLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Mod arşivi (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", Multiselect = true, Title = "Mod ekle" };
        if (dlg.ShowDialog(this) != true) return;
        await ImportMods(dlg.FileNames);
    }

    // ───────────────────────── Nexus ─────────────────────────

    private NexusWindow? _nexus;

    /// <summary>Instance that should receive the next nxm:// download (set when a free-account download is sent to the browser).</summary>
    public Instance? PendingNxmTarget { get; set; }

    private void Nexus_Click(object sender, RoutedEventArgs e) => OpenNexus(Selected);

    public NexusWindow OpenNexus(Instance? target)
    {
        if (_nexus == null)
        {
            _nexus = new NexusWindow(this, target) { Owner = this };
            _nexus.Closed += (_, _) => _nexus = null;
            _nexus.Show();
        }
        else
        {
            _nexus.SetTarget(target);
            if (_nexus.WindowState == WindowState.Minimized) _nexus.WindowState = WindowState.Normal;
            _nexus.Activate();
        }
        return _nexus;
    }

    public async void OpenNexusWithMods(Instance? target, IEnumerable<int> modIds, string title)
    {
        var w = await OpenNexusReady(target);
        await w.ShowMods(modIds, title);
    }

    /// <summary>Opens the Nexus window and waits until it is loaded.</summary>
    public async Task<NexusWindow> OpenNexusReady(Instance? target)
    {
        var w = OpenNexus(target);
        if (!w.IsLoaded)
        {
            var tcs = new TaskCompletionSource();
            w.Loaded += (_, _) => tcs.TrySetResult();
            await tcs.Task;
        }
        return w;
    }

    /// <summary>Refreshes everything that shows mods after a download/import.</summary>
    public void AfterModsInstalled(Instance? target)
    {
        if (target != null) InstanceChanged(target);
        foreach (var w in _editors.Values) w.ReloadMods();
        UpdateStatus();
    }

    /// <summary>Messages forwarded from a second launcher process (e.g. a browser opening an nxm:// link).</summary>
    public void OnExternalMessage(string message)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        if (message.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase)) HandleNxm(message);
    }

    public async void HandleNxm(string url)
    {
        var link = NxmLink.TryParse(url);
        if (link == null || !link.Game.Equals(Nexus.GameDomain, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Bu bağlantı bir Stardew Valley modu değil:\n" + url, "Nexus", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Nexus.HasKey)
        {
            MessageBox.Show(this, "İndirmek için önce Ayarlar'dan Nexus API anahtarınızı girin.", "Nexus", MessageBoxButton.OK, MessageBoxImage.Information);
            Settings_Click(this, new RoutedEventArgs());
            if (!Nexus.HasKey) return;
        }

        var target = PendingNxmTarget is { } p && _instances.Any(i => i.Id == p.Id) ? _instances.First(i => i.Id == p.Id) : Selected;
        PendingNxmTarget = null;

        var nexus = OpenNexus(target);
        string name = $"Mod #{link.ModId}";
        try { name = (await Nexus.GetModsAsync(new[] { link.ModId })).FirstOrDefault()?.Name ?? name; } catch { }
        await nexus.RunInstall(link.ModId, link.FileId, link, name);
    }

    // ───────────────────────── drag & drop ─────────────────────────

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; return; }
        e.Effects = DragDropEffects.Copy;
        DropText.Text = Selected != null
            ? $"Kütüphaneye ekle ve '{Selected.Name}' içinde etkinleştir"
            : "Modu kütüphaneye eklemek için bırakın";
        DropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await ImportMods(files);
    }

    private async Task ImportMods(string[] files)
    {
        var target = Selected;
        var result = await RunBusy(report =>
        {
            report("Modlar içe aktarılıyor…");
            var r = Store.ImportMods(files);
            if (target != null)
                foreach (var name in r.Imported)
                    Store.SetModEnabled(target, name, true);
            return r;
        });
        if (result == null) return;
        if (target != null) InstanceChanged(target);
        UpdateStatus();
        foreach (var w in _editors.Values) w.ReloadMods();
        var msg = result.Imported.Count > 0
            ? $"Eklendi: {string.Join(", ", result.Imported)}" + (target != null ? $"\n'{target.Name}' içinde etkinleştirildi." : "")
            : "Hiç mod eklenmedi.";
        if (result.Errors.Count > 0) msg += "\n\nHatalar:\n" + string.Join("\n", result.Errors);
        MessageBox.Show(this, msg, "Mod ekle", MessageBoxButton.OK,
            result.Errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private async Task<T?> RunBusy<T>(Func<Action<string>, T> work)
    {
        BusyOverlay.Visibility = Visibility.Visible;
        BusyText.Text = "";
        try
        {
            void Report(string s) => Dispatcher.BeginInvoke(() => BusyText.Text = s);
            return await Task.Run(() => work(Report));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            return default;
        }
        finally { BusyOverlay.Visibility = Visibility.Collapsed; }
    }
}
