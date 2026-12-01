using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace MultiFarm.Core;

public record NexusMod(int ModId, string Name, string Summary, string Author, string Version,
    long Downloads, long Endorsements, string? ThumbnailUrl, string? PictureUrl, DateTime? UpdatedAt)
{
    public string Url => Nexus.ModPageUrl(ModId);
    public string Stats => $"⬇ {Short(Downloads)}   ♥ {Short(Endorsements)}" + (UpdatedAt is { } d ? $"   ↻ {d:dd.MM.yyyy}" : "");
    private static string Short(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.#}M" : n >= 1000 ? $"{n / 1000.0:0.#}K" : n.ToString();
}

public record NexusFile(int FileId, string Name, string Version, string Category, long SizeBytes, DateTime Date, string Description)
{
    public string CategoryText => Category switch
    {
        "MAIN" => "Ana dosya",
        "OPTIONAL" => "Opsiyonel",
        "UPDATE" => "Güncelleme",
        "MISCELLANEOUS" => "Diğer",
        "OLD_VERSION" => "Eski sürüm",
        _ => Category
    };

    public static int CompareVersions(string a, string b)
    {
        static string Clean(string v) => v.Trim().TrimStart('v', 'V').Split('-', '+', ' ')[0];
        static System.Version? Parse(string v)
        {
            var c = Clean(v);
            if (!c.Contains('.')) c += ".0";
            return System.Version.TryParse(c, out var r) ? r : null;
        }
        if (Parse(a) is { } va && Parse(b) is { } vb) return va.CompareTo(vb);
        return string.Compare(Clean(a), Clean(b), StringComparison.OrdinalIgnoreCase);
    }
    public string Info => $"v{Version}  •  {SizeText}  •  {CategoryText}  •  {Date:dd.MM.yyyy}";
    public string SizeText => SizeBytes >= 1 << 20 ? $"{SizeBytes / 1048576.0:0.#} MB" : $"{Math.Max(1, SizeBytes / 1024)} KB";
    public bool IsMain => Category == "MAIN";
}

public record NexusUser(string Name, bool IsPremium);

/// <summary>nxm://stardewvalley/mods/1536/files/12345?key=..&amp;expires=..&amp;user_id=..</summary>
public record NxmLink(string Game, int ModId, int FileId, string? Key, long? Expires)
{
    public static NxmLink? TryParse(string url)
    {
        try
        {
            var u = new Uri(url.Trim().Trim('"'));
            if (!u.Scheme.Equals("nxm", StringComparison.OrdinalIgnoreCase)) return null;
            var seg = u.AbsolutePath.Trim('/').Split('/');
            // AbsolutePath = mods/1536/files/12345
            if (seg.Length < 4 || seg[0] != "mods" || seg[2] != "files") return null;
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            long? exp = long.TryParse(q["expires"], out var e) ? e : null;
            return new NxmLink(u.Host, int.Parse(seg[1]), int.Parse(seg[3]), q["key"], exp);
        }
        catch { return null; }
    }
}

public class NexusException : Exception
{
    public NexusException(string msg, bool premiumRequired = false, bool keyMissing = false) : base(msg)
    {
        PremiumRequired = premiumRequired;
        KeyMissing = keyMissing;
    }
    public bool PremiumRequired { get; }
    public bool KeyMissing { get; }
}

public static class Nexus
{
    public const string GameDomain = "stardewvalley";
    public const int GameId = 1303;

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MultiFarm/1.1");
        c.DefaultRequestHeaders.Add("Application-Name", "MultiFarm");
        c.DefaultRequestHeaders.Add("Application-Version", "1.1.0");
        return c;
    }

    public static string ModPageUrl(int modId) => $"https://www.nexusmods.com/{GameDomain}/mods/{modId}";
    public static string FilesPageUrl(int modId, int fileId) => $"https://www.nexusmods.com/{GameDomain}/mods/{modId}?tab=files&file_id={fileId}&nmm=1";
    public const string ApiKeyPage = "https://www.nexusmods.com/users/myaccount?tab=api%20access";

    // ───────────────────────── API key (DPAPI-protected) ─────────────────────────

    public static string? ApiKey
    {
        get
        {
            if (string.IsNullOrEmpty(Store.Config.NexusApiKey)) return null;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(Store.Config.NexusApiKey), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return null; }
        }
        set
        {
            Store.Config.NexusApiKey = string.IsNullOrWhiteSpace(value)
                ? ""
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
            Store.SaveConfig();
        }
    }

    public static bool HasKey => ApiKey != null;

    // ───────────────────────── GraphQL (public, no key) ─────────────────────────

    private const string ModFields = "modId name summary author version downloads endorsements thumbnailUrl pictureUrl updatedAt";

    private static async Task<JsonElement> GraphQL(string query, object? variables = null)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        using var res = await Http.PostAsync("https://api.nexusmods.com/v2/graphql", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new NexusException($"Nexus yanıt vermedi ({(int)res.StatusCode}).");
        var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.GetArrayLength() > 0)
            throw new NexusException("Nexus: " + errs[0].GetProperty("message").GetString());
        return doc.RootElement.GetProperty("data");
    }

    public enum SortBy { Downloads, Endorsements, Updated, Created }

    public static async Task<(List<NexusMod> Mods, int Total)> SearchAsync(string text, SortBy sort, int offset, int count = 30)
    {
        var filter = new JsonObject
        {
            ["gameDomainName"] = new JsonArray(new JsonObject { ["value"] = GameDomain, ["op"] = "EQUALS" }),
            ["adultContent"] = new JsonArray(new JsonObject { ["value"] = false, ["op"] = "EQUALS" })
        };
        if (!string.IsNullOrWhiteSpace(text))
            filter["name"] = new JsonArray(new JsonObject { ["value"] = text.Trim(), ["op"] = "WILDCARD" });
        var key = sort switch
        {
            SortBy.Endorsements => "endorsements",
            SortBy.Updated => "updatedAt",
            SortBy.Created => "createdAt",
            _ => "downloads"
        };
        var sortArr = new JsonArray(new JsonObject { [key] = new JsonObject { ["direction"] = "DESC" } });

        var data = await GraphQL(
            $"query($f: ModsFilter, $s: [ModsSort!], $o: Int, $c: Int) {{ mods(filter: $f, sort: $s, offset: $o, count: $c) {{ totalCount nodes {{ {ModFields} }} }} }}",
            new { f = filter, s = sortArr, o = offset, c = count });
        var mods = data.GetProperty("mods");
        return (mods.GetProperty("nodes").EnumerateArray().Select(ParseMod).ToList(), mods.GetProperty("totalCount").GetInt32());
    }

    public static async Task<List<NexusMod>> GetModsAsync(IEnumerable<int> ids)
    {
        var list = ids.Distinct().Select(id => new { gameDomain = GameDomain, modId = id }).ToList();
        if (list.Count == 0) return new();
        var data = await GraphQL(
            $"query($ids: [CompositeDomainWithIdInput!]!) {{ legacyModsByDomain(ids: $ids) {{ nodes {{ {ModFields} }} }} }}",
            new { ids = list });
        return data.GetProperty("legacyModsByDomain").GetProperty("nodes").EnumerateArray().Select(ParseMod).ToList();
    }

    public static async Task<List<NexusFile>> GetFilesAsync(int modId, bool includeOld = false)
    {
        var data = await GraphQL(
            "query($m: ID!, $g: ID!) { modFiles(modId: $m, gameId: $g) { fileId name version category sizeInBytes date description } }",
            new { m = modId.ToString(), g = GameId.ToString() });
        var hidden = includeOld ? new[] { "REMOVED", "ARCHIVED", "DELETED" } : new[] { "OLD_VERSION", "REMOVED", "ARCHIVED", "DELETED" };
        return data.GetProperty("modFiles").EnumerateArray()
            .Select(f => new NexusFile(
                f.GetProperty("fileId").GetInt32(),
                Str(f, "name"),
                Str(f, "version"),
                Str(f, "category"),
                long.TryParse(Str(f, "sizeInBytes"), out var s) ? s : 0,
                DateTimeOffset.FromUnixTimeSeconds(f.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0).LocalDateTime,
                CleanText(Str(f, "description"))))
            .Where(f => !hidden.Contains(f.Category))
            .OrderBy(f => f.IsMain ? 0 : 1).ThenByDescending(f => f.Date)
            .ToList();
    }

    private static NexusMod ParseMod(JsonElement e) => new(
        e.GetProperty("modId").GetInt32(),
        WebUtility.HtmlDecode(Str(e, "name")),
        WebUtility.HtmlDecode(Str(e, "summary")).Replace("<br />", " "),
        Str(e, "author"),
        Str(e, "version"),
        e.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt64() : 0,
        e.TryGetProperty("endorsements", out var en) && en.ValueKind == JsonValueKind.Number ? en.GetInt64() : 0,
        NullIfEmpty(Str(e, "thumbnailUrl")),
        NullIfEmpty(Str(e, "pictureUrl")),
        DateTime.TryParse(Str(e, "updatedAt"), out var u) ? u : null);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static string? NullIfEmpty(string s) => s == "" ? null : s;

    /// <summary>Strips BBCode/HTML tags Nexus uses in descriptions.</summary>
    private static string CleanText(string s) =>
        WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(s, @"\[/?[a-zA-Z*]+(=[^\]]*)?\]|<[^>]+>", ""), @"\s+", " ")).Trim();

    // ───────────────────────── v1 REST (needs key) ─────────────────────────

    private static HttpRequestMessage V1(string path, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "https://api.nexusmods.com/v1/" + path);
        req.Headers.Add("apikey", key ?? ApiKey ?? throw new NexusException("Nexus API anahtarı girilmemiş.", keyMissing: true));
        return req;
    }

    public static async Task<NexusUser> ValidateAsync(string key)
    {
        using var res = await Http.SendAsync(V1("users/validate.json", key.Trim()));
        if (res.StatusCode == HttpStatusCode.Unauthorized) throw new NexusException("API anahtarı geçersiz.");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var r = doc.RootElement;
        return new NexusUser(r.GetProperty("name").GetString() ?? "?", r.TryGetProperty("is_premium", out var p) && p.ValueKind == JsonValueKind.True);
    }

    public static async Task<string> GetDownloadUrlAsync(int modId, int fileId, string? nxmKey = null, long? expires = null)
    {
        var path = $"games/{GameDomain}/mods/{modId}/files/{fileId}/download_link.json";
        if (nxmKey != null) path += $"?key={Uri.EscapeDataString(nxmKey)}&expires={expires}";
        using var res = await Http.SendAsync(V1(path));
        if (res.StatusCode == HttpStatusCode.Forbidden)
            throw new NexusException("Doğrudan indirme sadece Nexus Premium hesaplarda mümkün.", premiumRequired: true);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new NexusException("Nexus API anahtarı geçersiz.", keyMissing: true);
        if (res.StatusCode == HttpStatusCode.Gone || res.StatusCode == HttpStatusCode.NotFound)
            throw new NexusException("Dosya bulunamadı ya da indirme bağlantısının süresi dolmuş.");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var first = doc.RootElement.EnumerateArray().FirstOrDefault();
        return first.ValueKind == JsonValueKind.Object && first.TryGetProperty("URI", out var uri)
            ? uri.GetString()!
            : throw new NexusException("Nexus indirme bağlantısı vermedi.");
    }

    public static async Task DownloadAsync(string url, string file, Action<double> progress, CancellationToken ct = default)
    {
        using var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        var total = res.Content.Headers.ContentLength ?? 0;
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        var buf = new byte[81920];
        long done = 0;
        int n;
        var last = DateTime.MinValue;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0 && (DateTime.Now - last).TotalMilliseconds > 150)
            {
                last = DateTime.Now;
                progress(done * 100.0 / total);
            }
        }
        progress(100);
    }

    // ───────────────────────── helpers ─────────────────────────

    public static int? IdFromUpdateKeys(IEnumerable<string> keys)
    {
        foreach (var k in keys)
        {
            var parts = k.Split(':', 2);
            if (parts.Length == 2 && parts[0].Trim().Equals("Nexus", StringComparison.OrdinalIgnoreCase))
            {
                var id = parts[1].Split('@')[0].Trim();
                if (int.TryParse(id, out var n) && n > 0) return n;
            }
        }
        return null;
    }

    /// <summary>Maps SMAPI UniqueIDs to Nexus mod IDs using SMAPI's mod database.</summary>
    public static async Task<Dictionary<string, int>> NexusIdsForUniqueIdsAsync(IEnumerable<string> uniqueIds)
    {
        var mods = uniqueIds.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => new { id, updateKeys = Array.Empty<string>() }).ToList();
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (mods.Count == 0) return result;
        var body = JsonSerializer.Serialize(new
        {
            mods,
            apiVersion = GameLocator.SmapiVersion == "yok" ? "4.0.0" : GameLocator.SmapiVersion,
            gameVersion = GameLocator.GameVersion,
            platform = "Windows",
            includeExtendedMetadata = true
        });
        using var res = await Http.PostAsync("https://smapi.io/api/v3.0/mods", new StringContent(body, Encoding.UTF8, "application/json"));
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object &&
                m.TryGetProperty("nexusID", out var nid) && nid.ValueKind == JsonValueKind.Number)
                result[e.GetProperty("id").GetString()!] = nid.GetInt32();
        return result;
    }
}

/// <summary>Registers this app as the handler for nxm:// links ("Mod Manager Download" on Nexus).</summary>
public static class NxmProtocol
{
    private const string KeyPath = @"Software\Classes\nxm";
    private static string ExePath => Environment.ProcessPath ?? "";

    public static bool IsRegistered()
    {
        using var k = Registry.CurrentUser.OpenSubKey(KeyPath + @"\shell\open\command");
        return (k?.GetValue(null) as string)?.Contains(ExePath, StringComparison.OrdinalIgnoreCase) == true;
    }

    public static string? CurrentHandler()
    {
        using var k = Registry.CurrentUser.OpenSubKey(KeyPath + @"\shell\open\command");
        return k?.GetValue(null) as string;
    }

    public static void Register()
    {
        using var root = Registry.CurrentUser.CreateSubKey(KeyPath);
        root.SetValue(null, "URL:NXM Protocol");
        root.SetValue("URL Protocol", "");
        using (var icon = root.CreateSubKey("DefaultIcon")) icon.SetValue(null, $"\"{ExePath}\",0");
        using var cmd = root.CreateSubKey(@"shell\open\command");
        cmd.SetValue(null, $"\"{ExePath}\" \"%1\"");
    }

    public static void Unregister()
    {
        if (IsRegistered()) Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false);
    }
}

public static class ModInstaller
{
    public record Result(List<string> Imported, List<string> Errors, List<string> MissingDependencies);

    /// <summary>Downloads a Nexus file, installs it into the library and enables it (plus its dependencies) in the target instance.</summary>
    public static async Task<Result> InstallNexusFileAsync(int modId, int fileId, NxmLink? link, Instance? target,
        Action<string> status, Action<double>? progress = null)
    {
        status("İndirme bağlantısı alınıyor…");
        var url = await Nexus.GetDownloadUrlAsync(modId, fileId, link?.Key, link?.Expires);
        var name = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).LocalPath));
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) name = $"{modId}-{fileId}.zip";
        var dir = Path.Combine(Path.GetTempPath(), "MultiFarm_dl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, name);
            await Nexus.DownloadAsync(url, file, p => { status($"İndiriliyor: {name}  %{p:0}"); progress?.Invoke(p); });
            return await InstallFileAsync(file, target, status);
        }
        finally { try { FileUtil.SafeDelete(dir); } catch { } }
    }

    /// <summary>Installs a downloaded archive into the library and enables it (plus dependencies) in the target instance.</summary>
    public static Task<Result> InstallFileAsync(string file, Instance? target, Action<string> status)
    {
        status("Kuruluyor…");
        return Task.Run(() =>
        {
            var r = Store.ImportMods(new[] { file });
            var missing = new List<string>();
            if (target != null && r.Imported.Count > 0)
            {
                foreach (var n in r.Imported) Store.SetModEnabled(target, n, true);
                missing = ModAnalysis.FixDependencies(target, Store.ScanLibrary());
            }
            return new Result(r.Imported, r.Errors, missing);
        });
    }
}
