using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MultiFarm.Core;

namespace MultiFarm;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        GamePathBox.Text = Store.Config.GamePath;
        LibraryBox.Text = Store.LibraryDir;
        MinimizeBox.IsChecked = Store.Config.CloseOnLaunch;
        KeyBox.Text = Nexus.ApiKey ?? "";
        UpdateNxm();
    }

    private void UpdateNxm()
    {
        var on = NxmProtocol.IsRegistered();
        NxmInfo.Text = on
            ? "✓ Nexus'taki \"Mod Manager Download\" bağlantıları bu launcher ile açılıyor (ücretsiz hesapla indirme için gerekli)."
            : "Nexus'taki \"Mod Manager Download\" bağlantıları bu launcher ile açılmıyor." +
              (NxmProtocol.CurrentHandler() is { } h ? $"\nŞu an: {h}" : "");
        NxmInfo.Foreground = (System.Windows.Media.Brush)FindResource(on ? "Accent" : "Sub");
        NxmButton.Content = on ? "Kaldır" : "Bu launcher açsın";
    }

    private void Nxm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (NxmProtocol.IsRegistered()) NxmProtocol.Unregister();
            else NxmProtocol.Register();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Hata"); }
        UpdateNxm();
    }

    private void GetKey_Click(object sender, RoutedEventArgs e) => FileUtil.OpenUrl(Nexus.ApiKeyPage);

    private async void ValidateKey_Click(object sender, RoutedEventArgs e)
    {
        var key = KeyBox.Text.Trim();
        if (key == "") { KeyInfo.Text = "Anahtar boş."; return; }
        KeyInfo.Text = "Doğrulanıyor…";
        KeyInfo.Foreground = (System.Windows.Media.Brush)FindResource("Sub");
        try
        {
            var u = await Nexus.ValidateAsync(key);
            Nexus.ApiKey = key;
            KeyInfo.Text = $"✓ {u.Name} — " + (u.IsPremium
                ? "Premium: modlar doğrudan launcher içinden iner."
                : "Ücretsiz hesap: indirme sitedeki \"Slow download\" düğmesiyle başlar, dosya otomatik buraya gelir (nxm ayarını açın).");
            KeyInfo.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
        }
        catch (Exception ex)
        {
            KeyInfo.Text = "✗ " + ex.Message;
            KeyInfo.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        }
    }

    private void GamePathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var p = GamePathBox.Text.Trim();
        if (!GameLocator.IsValid(p))
        {
            GameInfo.Text = "✗ Bu klasörde 'Stardew Valley.dll' yok";
            GameInfo.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
            return;
        }
        var smapi = GameLocator.HasSmapi(p) ? "SMAPI " + GameLocator.Version(p, "StardewModdingAPI.dll") : "SMAPI kurulu değil!";
        GameInfo.Text = $"✓ Stardew Valley {GameLocator.Version(p, "Stardew Valley.dll")}  •  {smapi}";
        GameInfo.Foreground = (System.Windows.Media.Brush)FindResource(GameLocator.HasSmapi(p) ? "Accent" : "Warn");
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        var p = GameLocator.Find();
        if (p != null) GamePathBox.Text = p;
        else MessageBox.Show(this, "Oyun otomatik bulunamadı. 'Gözat' ile seçin.", "Bulunamadı");
    }

    private void BrowseGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Stardew Valley klasörünü seçin" };
        if (dlg.ShowDialog(this) == true) GamePathBox.Text = dlg.FolderName;
    }

    private void MoveLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Yeni kütüphane klasörünü seçin" };
        if (dlg.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, $"Tüm modlar şuraya taşınacak:\n{dlg.FolderName}\n\nDevam edilsin mi?", "Kütüphaneyi taşı",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            Cursor = System.Windows.Input.Cursors.Wait;
            Store.MoveLibrary(dlg.FolderName);
            LibraryBox.Text = Store.LibraryDir;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { Cursor = null; }
    }

    private void ImportLegacy_Click(object sender, RoutedEventArgs e)
    {
        ApplySettings();
        DialogResult = true;
        if (Application.Current.MainWindow is MainWindow m) m.ImportLegacy_Click(sender, e);
    }

    private void ApplySettings()
    {
        var p = GamePathBox.Text.Trim();
        if (GameLocator.IsValid(p)) Store.Config.GamePath = p;
        Store.Config.CloseOnLaunch = MinimizeBox.IsChecked == true;
        var key = KeyBox.Text.Trim();
        if (key != (Nexus.ApiKey ?? "")) Nexus.ApiKey = key; // also saves config
        Store.SaveConfig();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!GameLocator.IsValid(GamePathBox.Text.Trim()) &&
            MessageBox.Show(this, "Oyun klasörü geçersiz; bu ayar kaydedilmeyecek. Devam edilsin mi?", "Uyarı",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        ApplySettings();
        DialogResult = true;
    }
}
