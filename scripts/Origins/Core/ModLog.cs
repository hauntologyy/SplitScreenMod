namespace Etkramer.SplitScreen;

// The mod's log: lines go to BmSDK's log and to Logs\SplitScreenMod-log.txt inside this mod's own folder, so the log travels
// with the mod. Off unless mod.toml has  mod_log = true  under [options], so normal play writes nothing. The option is read
// once the mod's options are loaded; anything logged before that is dropped.
// Every line is appended (and so on disk) at once, so after a crash the last lines show what the mod saw last.
// Each game session starts with a "===== session" header; a log over 5 MB is moved to SplitScreenMod-log.old.txt first.
// Force() writes even with mod_log = false: used for things the player asks for explicitly (Shift+T / Shift+Y).
internal static class ModLog
{
    // 2026-12-22 (user: "add a version number for V1.0"): the mod's version, shown in each log session header (also in mod.toml and the README).
    public const string Version = "1.0";

    // 2026-12-11: mod_log_extended = true (for long boss fights, 15-20 min): every per-topic line cap is 10x
    // (ModLog.Cap), the log moves to .old.txt only past 50 MB instead of 5 MB, and BossFocus writes a boss heartbeat.
    private static long MaxBytes => Extended ? 50L * 1024 * 1024 : 5L * 1024 * 1024;
    private static bool s_extended;

    public static bool Extended => Init() && s_extended;

    // A per-topic line cap: as written normally, 10x with mod_log_extended.
    public static int Cap(int n) => Extended ? n * 10 : n;

    private static bool? s_enabled;
    private static string? s_filePath;
    private static bool s_started;

    // True once the mod's options could be read (s_enabled and s_filePath are then set).
    private static bool Init()
    {
        if (s_enabled.HasValue)
        {
            return true;
        }

        try
        {
            var mod = SplitScreen.Instance?.Mod;
            if (mod == null)
            {
                return false; // options not loaded yet: ask again next time
            }
            s_filePath = System.IO.Path.Combine(mod.DirectoryPath, "Logs", "SplitScreenMod-log.txt");
            s_enabled = mod.Config.TryGetValue("options", out var o)
                        && o is Tomlyn.Model.TomlTable opts
                        && opts.TryGetValue("mod_log", out var v)
                        && Convert.ToBoolean(v);
            s_extended = s_enabled == true
                         && mod.Config.TryGetValue("options", out var o2)
                         && o2 is Tomlyn.Model.TomlTable opts2
                         && opts2.TryGetValue("mod_log_extended", out var x)
                         && Convert.ToBoolean(x);
        }
        catch
        {
            s_enabled = false;
        }
        return true;
    }

    public static bool Enabled => Init() && s_enabled == true;

    public static void Write(string message)
    {
        if (!Enabled)
        {
            return;
        }
        Append(message);
        Debug.Log(message);
    }

    // Written whether or not mod_log is on.
    public static void Force(string message)
    {
        if (Init() && s_filePath != null)
        {
            Append(message);
        }
        Debug.Log(message);
    }

    private static void Append(string message)
    {
        try
        {
            if (!s_started)
            {
                s_started = true;
                Start();
            }
            System.IO.File.AppendAllText(s_filePath!, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Never let logging break the game.
        }
    }

    private static void Start()
    {
        var path = s_filePath!;
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var file = new System.IO.FileInfo(path);
        if (file.Exists && file.Length > MaxBytes)
        {
            System.IO.File.Copy(path, System.IO.Path.ChangeExtension(path, ".old.txt"), true);
            System.IO.File.Delete(path);
        }
        System.IO.File.AppendAllText(
            path,
            $"{Environment.NewLine}===== session {DateTime.Now:yyyy-MM-dd HH:mm:ss} (V{Version}, mod_log={s_enabled}, extended={s_extended}) ====={Environment.NewLine}"
        );

        // A .NET exception nobody caught ends the game; put it in this log too, since BmSDK's own log is replaced on the next start.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                System.IO.File.AppendAllText(
                    path,
                    $"[{DateTime.Now:HH:mm:ss.fff}] CRASH: unhandled .NET exception (terminating={e.IsTerminating}): {e.ExceptionObject}{Environment.NewLine}"
                );
            }
            catch
            {
                // nothing more to do
            }
        };
    }
}
