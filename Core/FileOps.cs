using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MultiFarm.Core;

/// <summary>NTFS directory junctions (no admin / developer mode needed).</summary>
public static class Junction
{
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    public static void Create(string link, string target)
    {
        target = Path.GetFullPath(target).TrimEnd('\\');
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);
        Directory.CreateDirectory(link);

        byte[] sub = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = Encoding.Unicode.GetBytes(target);
        int pathLen = sub.Length + 2 + print.Length + 2;
        var buf = new byte[16 + pathLen];
        using (var w = new BinaryWriter(new MemoryStream(buf)))
        {
            w.Write(IO_REPARSE_TAG_MOUNT_POINT);
            w.Write((ushort)(8 + pathLen));
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)sub.Length);
            w.Write((ushort)(sub.Length + 2));
            w.Write((ushort)print.Length);
            w.Write(sub); w.Write((ushort)0);
            w.Write(print); w.Write((ushort)0);
        }

        using var h = CreateFileW(link, GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var e = new Win32Exception();
            TryRemoveEmpty(link);
            throw e;
        }
        if (!DeviceIoControl(h, FSCTL_SET_REPARSE_POINT, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            var e = new Win32Exception();
            h.Dispose();
            TryRemoveEmpty(link);
            throw e;
        }
    }

    private static void TryRemoveEmpty(string dir) { try { Directory.Delete(dir, false); } catch { } }

    public static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch { return false; }
    }

    public static string? GetTarget(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget; }
        catch { return null; }
    }

    /// <summary>Removes the link only — never touches the target's contents.</summary>
    public static void Remove(string link) => Directory.Delete(link, false);
}

public static class FileUtil
{
    /// <summary>Deletes a directory tree, removing junctions without following them.</summary>
    public static void SafeDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        if (Junction.IsLink(dir)) { Junction.Remove(dir); return; }
        foreach (var sub in Directory.GetDirectories(dir)) SafeDelete(sub);
        foreach (var f in Directory.GetFiles(dir))
        {
            File.SetAttributes(f, FileAttributes.Normal);
            File.Delete(f);
        }
        Directory.Delete(dir, false);
    }

    public static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dest, Path.GetFileName(d)));
    }

    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return s == "" ? "instance" : s;
    }

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUrl(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
}
