using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;

namespace GRAssist;

/// <summary>
/// v0.20.3 — per-session preservation with bounded disk use for the plugin's own logs.
///
/// The live paths stay exactly where the notes/tools expect them
/// (<c>plugin-heartbeat.log</c>, <c>graassist-imgui.log</c>); on startup the
/// PREVIOUS session's file is renamed into <c>logs\</c> under a timestamp taken from that
/// file's own last write (i.e. when the previous session actually ended), then a fresh live file is
/// opened by the first write. <c>BepInEx\LogOutput.log</c> is handled the same way, but only once it
/// exceeds <see cref="BepInExLogCapBytes"/> (AppendLog=true makes it unbounded across launches).
///
/// This class performs FILE IO ONLY — it must stay callable from <see cref="Plugin.Load"/> before any
/// game API is touched. Every archive/prune action appends one <c>LOG_RETENTION</c> heartbeat line.
/// </summary>
internal static class LogArchive
{
    /// <summary>Newest archives kept per log family (heartbeat / imgui / bepinex).</summary>
    internal const int KeepPerFamily = 20;

    /// <summary>Total cap for everything under <c>logs\</c>.</summary>
    internal const long MaxTotalBytes = 200L * 1024 * 1024;

    /// <summary>Startup rotation threshold for <c>BepInEx\LogOutput.log</c> (AppendLog=true).</summary>
    internal const long BepInExLogCapBytes = 32L * 1024 * 1024;

    private static readonly DateTime SessionStart = DateTime.Now;
    private static readonly List<string> Notes = new();
    private static string _dir;
    private static int _archived;
    private static int _pruned;

    /// <summary>
    /// Archive the previous session's logs, rotate an oversized BepInEx log, then enforce retention.
    /// Returns one line per action; the caller emits them through <see cref="Plugin.Heartbeat"/>.
    /// </summary>
    internal static IReadOnlyList<string> Startup(string diagnosticsDir)
    {
        Notes.Clear();
        _archived = 0;
        _pruned = 0;
        try
        {
            _dir = Path.Combine(diagnosticsDir, "logs");
            Directory.CreateDirectory(_dir);

            // Two game instances would fight over the same live files; never steal a live log.
            int instances = InstanceCount();
            if (instances > 1)
            {
                Note($"skip all reason=multi-instance running={instances} (live logs left untouched)");
            }
            else
            {
                RotateFile(Path.Combine(diagnosticsDir, "plugin-heartbeat.log"), "heartbeat");
                // The native host opens graassist-imgui.log from DllMain; rotating here (before
                // ImGuiBackend.Init -> NativeLibrary.Load) means the C++ side never sees the old file.
                RotateFile(Path.Combine(diagnosticsDir, "graassist-imgui.log"), "imgui");
                RotateBepInExLog();
            }

            Prune();
            Note($"session start archived={_archived} pruned={_pruned} keep<={KeepPerFamily}/family " +
                 $"total<={MaxTotalBytes / (1024 * 1024)}MB bepinexRotate>={BepInExLogCapBytes / (1024 * 1024)}MB");
        }
        catch (Exception e)
        {
            Note("err " + e.GetType().Name + ": " + e.Message);
        }
        return Notes.ToArray();
    }

    private static void Note(string line) => Notes.Add(line);

    /// <summary>
    /// v0.33.0: mid-session rotation of a LIVE log that passed its size cap (the caller has closed its handle).
    /// The file is renamed into <c>logs\</c> as <c>&lt;family&gt;-&lt;now&gt;-live.log</c>, which the startup
    /// <see cref="Prune"/> treats like any other archive of that family. Returns a short note for the log line.
    /// </summary>
    internal static string RotateLive(string source, string family)
    {
        try
        {
            if (_dir == null) { _dir = Path.Combine(Path.GetDirectoryName(source) ?? ".", "logs"); }
            Directory.CreateDirectory(_dir);
            string dest = NextArchivePath(family, DateTime.Now);
            dest = Path.Combine(_dir, Path.GetFileNameWithoutExtension(dest) + "-live.log");
            for (int i = 1; File.Exists(dest); i++)
                dest = Path.Combine(_dir, $"{family}-{DateTime.Now:yyyyMMdd-HHmmss}-live-{i}.log");
            File.Move(source, dest);
            return "'logs\\" + Path.GetFileName(dest) + "'";
        }
        catch (Exception e) { return "rotate-failed " + e.GetType().Name + ": " + e.Message; }
    }

    private static int InstanceCount()
    {
        try { return Process.GetProcessesByName("Gunfire Reborn").Length; }
        catch { return 1; }
    }

    /// <summary>Rename <paramref name="source"/> into the archive directory (unique name, source mtime).</summary>
    private static void RotateFile(string source, string family)
    {
        try
        {
            var fi = new FileInfo(source);
            if (!fi.Exists) { Note($"archive skip family={family} reason=missing"); return; }
            if (fi.Length == 0) { Note($"archive skip family={family} reason=empty"); return; }

            string dest = NextArchivePath(family, fi.LastWriteTime);
            long size = fi.Length;
            File.Move(source, dest);
            _archived++;
            Note($"archive family={family} size={size} -> 'logs\\{Path.GetFileName(dest)}'");
        }
        catch (Exception e)
        {
            Note($"archive err family={family} {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// BepInEx opens <c>LogOutput.log</c> with <c>FileShare.Read</c>, so a plain rename fails. Above the
    /// cap we briefly swap the <see cref="DiskLogListener"/> (public collection API), move the file and
    /// re-add an equivalent listener; a failure is logged and the old listener is put back.
    /// </summary>
    private static void RotateBepInExLog()
    {
        string path = Path.Combine(Paths.BepInExRootPath, "LogOutput.log");
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { Note("bepinex skip reason=missing"); return; }
            long size = fi.Length;
            if (size < BepInExLogCapBytes) return;      // still bounded; no action line

            var old = Logger.Listeners.OfType<DiskLogListener>().FirstOrDefault();
            if (old == null) { Note("bepinex skip reason=no-disk-listener"); return; }

            LogLevel levels = old.DisplayedLogLevel;
            bool instant = PrivateBool(old, "InstantFlushing");
            Logger.Listeners.Remove(old);
            try { old.Dispose(); } catch { }

            string dest = NextArchivePath("bepinex", fi.LastWriteTime);
            bool moved = false;
            try
            {
                File.Move(path, dest);
                moved = true;
                _archived++;
            }
            catch (Exception e)
            {
                Note("bepinex archive err " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                // Always restore a disk listener (same levels/flushing as the one we removed).
                try
                {
                    Logger.Listeners.Add(new DiskLogListener("LogOutput.log", levels, appendLog: true,
                                                             delayedFlushing: !instant, fileLimit: 5));
                }
                catch (Exception e) { Note("bepinex reopen err " + e.GetType().Name + ": " + e.Message); }
            }
            if (moved)
                Note($"archive family=bepinex size={size} -> 'logs\\{Path.GetFileName(dest)}' (cap=" +
                     $"{BepInExLogCapBytes / (1024 * 1024)}MB)");
        }
        catch (Exception e)
        {
            Note("bepinex err " + e.GetType().Name + ": " + e.Message);
        }
    }

    private static bool PrivateBool(object o, string name)
    {
        try
        {
            var p = o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return p != null && p.GetValue(o) is bool b && b;
        }
        catch { return false; }
    }

    /// <summary>Count cap (newest N per family) + total size cap, oldest first; never the current session.</summary>
    private static void Prune()
    {
        string[] families = { "heartbeat-", "imgui-", "bepinex-" };
        var all = new List<FileInfo>();
        foreach (string f in families)
        {
            var files = new DirectoryInfo(_dir).GetFiles(f + "*.log")
                                               .OrderByDescending(x => x.LastWriteTimeUtc)
                                               .ToList();
            for (int i = KeepPerFamily; i < files.Count; i++) all.Add(files[i]);
        }

        // Whatever is left after the count cap, then the total-size cap (oldest first).
        var survivors = new DirectoryInfo(_dir).GetFiles("*.log")
                                               .Where(x => families.Any(f => x.Name.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                                               .Where(x => !all.Any(d => string.Equals(d.FullName, x.FullName, StringComparison.OrdinalIgnoreCase)))
                                               .OrderByDescending(x => x.LastWriteTimeUtc)
                                               .ToList();
        long total = survivors.Sum(x => x.Length);
        for (int i = survivors.Count - 1; i >= 0 && total > MaxTotalBytes; i--)
        {
            all.Add(survivors[i]);
            total -= survivors[i].Length;
        }

        foreach (var fi in all.OrderBy(x => x.LastWriteTimeUtc))
        {
            if (fi.LastWriteTime > SessionStart) continue;   // never delete anything newer than this session
            try
            {
                long size = fi.Length;
                fi.Delete();
                _pruned++;
                Note($"prune family={Family(fi.Name)} name='{fi.Name}' size={size}");
            }
            catch (Exception e)
            {
                Note($"prune err name='{fi.Name}' {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static string Family(string name) =>
        name.StartsWith("heartbeat-", StringComparison.OrdinalIgnoreCase) ? "heartbeat" :
        name.StartsWith("imgui-", StringComparison.OrdinalIgnoreCase) ? "imgui" : "bepinex";

    private static string NextArchivePath(string family, DateTime stamp)
    {
        string baseName = $"{family}-{stamp:yyyyMMdd-HHmmss}";
        string dest = Path.Combine(_dir, baseName + ".log");
        for (int i = 1; File.Exists(dest); i++) dest = Path.Combine(_dir, baseName + "-" + i + ".log");
        return dest;
    }
}
