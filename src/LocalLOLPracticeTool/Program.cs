using Avalonia;

namespace LocalLOLPracticeTool;

/// <summary>
/// Fiona_LOL. Runs as its own program: no arguments opens the practice stage; <c>--shot &lt;png&gt; [--frames N]</c>
/// loads the same stage, renders frames and writes one picture, which is how this project is verified without a
/// human looking at the screen.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // A checkout keeps data/hashes at the repository root; a downloaded folder has none, and the engine would
        // then fall back to the working directory. Only invent the folder beside the executable when the search
        // upward finds nothing, so a dev build still reads the one checked into the repo.
        PinDataFolder();

        CrashLog(null, "start " + string.Join(' ', args));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog(e.ExceptionObject as Exception, "unhandled");
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog(e.Exception, "unobserved"); e.SetObserved(); };

        // --sync-hashes: fetch the WAD/bin hash dictionary into data/hashes. Needed once on a fresh download;
        // the dictionary is third-party data (CommunityDragon) and is not redistributed with this program.
        if (args.Length >= 1 && args[0].Equals("--sync-hashes", StringComparison.OrdinalIgnoreCase))
            return SyncHashes();

        // --pack <folder> [--source <game folder>]: rebuild the self-contained content folder from an installed
        // client. It runs through the normal stage load, so what gets packed is exactly what the program reads.
        if (args.Length >= 2 && args[0].Equals("--pack", StringComparison.OrdinalIgnoreCase))
        {
            PracticeWindow.PackRoot = args[1];
            for (int i = 2; i + 1 < args.Length; i++)
                if (args[i].Equals("--source", StringComparison.OrdinalIgnoreCase)) PracticeWindow.PackSource = args[i + 1];
            PracticeWindow.Launch = new(null, 1, 0, null, false);
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        var options = LaunchOptions.Parse(args);
        if (options.Error is { Length: > 0 })
        {
            CrashLog(null, "bad arguments: " + options.Error);
            Console.Error.WriteLine(options.Error);
            return 2;
        }
        PracticeWindow.Launch = options;
        int exit = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        // a load that failed sets the exit code from inside the window; the desktop lifetime still reports 0
        if (exit == 0) exit = Environment.ExitCode;
        CrashLog(null, "exit " + exit);
        return exit;
    }

    /// <summary>Pins the engine's data folder beside the executable when the search upward finds no
    /// <c>data/hashes</c>, so a portable download never reads (or writes) the working directory's.</summary>
    private static void PinDataFolder()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "data", "hashes"))) return;
        try { Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "data", "hashes")); } catch { }
    }

    /// <summary>
    /// Ends a headless run (<c>--shot</c>, <c>--pack</c>, <c>--demo</c>) with an exit code.
    ///
    /// <para>Closing the window from inside its own startup callback races Avalonia's lifetime and throws a
    /// NullReferenceException out of <c>StartCore</c>, which then looks like a crash with a meaningless exit code.
    /// Asking the lifetime to shut down, from a later dispatcher tick, is the version that works.</para>
    /// </summary>
    internal static void EndHeadless(int exitCode)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Avalonia.Application.Current?.ApplicationLifetime
                    is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown(exitCode);
                else Environment.Exit(exitCode);
            }
            catch { Environment.Exit(exitCode); }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    internal static void CrashLog(Exception? ex, string tag)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "practice-run.log"),
                DateTime.Now.ToString("HH:mm:ss") + "  " + tag + (ex is null ? "" : ": " + ex) + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>Downloads the hash dictionary into <c>data/hashes</c>. Console output because this is the one
    /// command that runs before any window exists.</summary>
    private static int SyncHashes()
    {
        try
        {
            Console.WriteLine("syncing the hash dictionary into data/hashes …");
            var service = new ReyEngine.Core.Hashing.HashSyncService();
            var hashes = service.SyncAsync(line => { Console.WriteLine(line); CrashLog(null, line); })
                .GetAwaiter().GetResult();
            if (hashes is null || hashes.IsEmpty)
            {
                Console.Error.WriteLine("hash sync failed: nothing was downloaded");
                return 1;
            }
            Console.WriteLine($"hashes ready: {hashes.WadCount} wad / {hashes.BinCount} bin");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("hash sync failed: " + ex.Message);
            CrashLog(ex, "sync-hashes");
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}

/// <summary>What the command line asked for.</summary>
internal sealed record LaunchOptions(string? ShotPath, int Frames, int DelayMs, string? Error, bool Demo)
{
    public const string Usage =
        "usage: Fiona_LOL.exe [--demo] [--shot <png>] [--frames <n>] [--delay <ms>]\n"
        + "       Fiona_LOL.exe --sync-hashes\n"
        + "       Fiona_LOL.exe --pack <folder> [--source <league game folder>]";

    public static LaunchOptions Parse(string[] args)
    {
        string? shot = null;
        int frames = 8, delay = 0;
        bool demo = false;
        for (int i = 0; i < args.Length; i++)
        {
            bool HasValue() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            switch (args[i].ToLowerInvariant())
            {
                case "--shot":
                    if (!HasValue()) return new(null, 0, 0, "--shot needs a file. " + Usage, false);
                    shot = args[++i];
                    break;
                case "--demo":
                    demo = true;
                    break;
                case "--frames":
                    if (!HasValue() || !int.TryParse(args[++i], out frames) || frames < 1) return new(null, 0, 0, "--frames needs a positive number. " + Usage, false);
                    break;
                case "--delay":
                    if (!HasValue() || !int.TryParse(args[++i], out delay) || delay < 0) return new(null, 0, 0, "--delay needs a number. " + Usage, false);
                    break;
                default:
                    return new(null, 0, 0, $"unknown option '{args[i]}'. " + Usage, false);
            }
        }
        return new(shot, frames, delay, null, demo);
    }
}
