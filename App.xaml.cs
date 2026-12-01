using System.IO.Pipes;
using System.Windows;
using MultiFarm.Core;

namespace MultiFarm;

public partial class App : Application
{
    // A custom data folder (MULTIFARM_HOME) gets its own lock/pipe so it can run beside the normal launcher.
    private static readonly string Suffix = Environment.GetEnvironmentVariable("MULTIFARM_HOME") is { Length: > 0 } h
        ? "." + (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(h) : "";
    private static readonly string MutexName = "MultiFarm.SingleInstance" + Suffix;
    private static readonly string PipeName = "MultiFarm.Pipe" + Suffix;
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        var nxm = e.Args.FirstOrDefault(a => a.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Already running: hand the link (or just "show yourself") to the running instance.
            SendToRunning(nxm ?? "activate");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            MessageBox.Show(args.Exception.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        Store.Load();
        base.OnStartup(e);

        // nxm:// links were registered to the old exe name → point them at this exe.
        try
        {
            if (NxmProtocol.CurrentHandler() is { } h && h.Contains("StardewLauncher.exe", StringComparison.OrdinalIgnoreCase))
                NxmProtocol.Register();
        }
        catch { }

        // leftover from an in-place update
        try
        {
            var old = Path.Combine(AppContext.BaseDirectory, "MultiFarm.old.exe");
            if (File.Exists(old)) File.Delete(old);
        }
        catch { }

        var main = new MainWindow();
        MainWindow = main;
        if (nxm != null) main.Loaded += (_, _) => main.HandleNxm(nxm);
        main.Show();
        StartPipeServer(main);
    }

    private void StartPipeServer(MainWindow main)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    var msg = reader.ReadToEnd().Trim();
                    if (msg != "") Dispatcher.BeginInvoke(() => main.OnExternalMessage(msg));
                }
                catch (Exception ex) { LogError(ex); Thread.Sleep(500); }
            }
        }) { IsBackground = true, Name = "ipc" };
        thread.Start();
    }

    private static void SendToRunning(string message)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            using var writer = new StreamWriter(client);
            writer.Write(message);
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }

    public static void LogError(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(Store.DataRoot, "launcher-errors.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
