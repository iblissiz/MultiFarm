# Multi Farm

**Stardew Valley için Prism Launcher tarzı mod yöneticisi.** Her mod paketi (instance) kendi mod listesine sahip ayrı bir oyun profilidir; oyun klasöründe dosya taşımadan, tek tıkla istediğin paketle oyunu başlatırsın.

*A Prism Launcher–style multi-instance mod manager for Stardew Valley (Windows, SMAPI).*

## Özellikler

- **Instance / mod paketi sistemi** — her paketin kendi `Mods` klasörü var; oyun SMAPI'nin `--mods-path` seçeneğiyle o klasörden açılır. Oyun klasörüne dokunulmaz.
- **Tek kopya mod kütüphanesi** — modlar bir kez saklanır, paketlere NTFS junction ile bağlanır. Modu açıp kapatmak anında olur, disk harcamaz.
- **Nexus Mods entegrasyonu**
  - Launcher içinden arama, sıralama, açıklama ve dosya listesi
  - Duruma göre düğme: **İndir / Güncelle / Pakete ekle / Kurulu**
  - **▾ sürüm seçici** (eski sürümler dahil)
  - Bilgisayarda zaten kurulu modlar indirilmeden pakete eklenir
  - Premium hesapta doğrudan indirme; ücretsiz hesapta Nexus sayfası launcher içinde açılır, "Slow download" sonrası otomatik kurulum
  - `nxm://` ("Mod Manager Download") bağlantı desteği
- **Bağımlılık kontrolü** — eksik bağımlılıklar işaretlenir; kütüphanede varsa otomatik açılır, yoksa Nexus'ta bulunur.
- **Güncellemeler** — SMAPI'nin güncelleme API'siyle denetim, **Tümünü güncelle**; güncellerken `config.json` ayarları korunur.
- **Arşivler** — `.zip`, `.7z`, `.rar` (yedek olarak 7-Zip / Windows `tar`), sürükle-bırak.
- **Loglar** — SMAPI logu canlı izleme, sadece hata/uyarı filtresi, her instance için log arşivi, smapi.io'da paylaşma.
- Oynama süresi, gruplar, notlar, renkler.
- Eski RWE Labs "Stardew Valley Mod Manager" modlarını ve preset'lerini içe aktarma.

## Gereksinimler

- Windows 10/11
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- Stardew Valley + [SMAPI](https://smapi.io)
- WebView2 Runtime (Windows 11'de hazır gelir)

## Derleme

```powershell
dotnet build -c Release
# tek dosya exe:
dotnet publish -c Release -r win-x64 -p:SelfContained=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

## Veriler nerede?

| Ne | Konum |
|---|---|
| Ayarlar, instance'lar, mod kütüphanesi | `%APPDATA%\MultiFarm` |
| Nexus API anahtarı | `config.json` içinde, Windows DPAPI ile şifreli |

Taşınabilir kullanım veya test için `MULTIFARM_HOME` ortam değişkeniyle farklı bir veri klasörü verilebilir.

## Notlar

- Oyun kayıtları (Saves) tüm instance'larda ortaktır (SMAPI farklı kayıt klasörünü desteklemez).
- Nexus ücretsiz hesaplarda indirmenin sitedeki düğmeyle başlatılmasını şart koşar; Multi Farm bu kuralı atlatmaz.
- Stardew Valley, ConcernedApe'in tescilli markasıdır. Bu proje resmi değildir ve ConcernedApe, Nexus Mods veya SMAPI ile bağlantılı değildir.
