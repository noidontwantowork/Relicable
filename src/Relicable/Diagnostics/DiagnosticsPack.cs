using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Relicable.Diagnostics;

// One-click diagnostic bundle, for players whose client has no MCP/debug tooling attached.
//
// Enabled only while /relic config -> 诊断 -> 启用调试日志 is ON: without the debug lines there is
// nothing worth sending. Double-clicking the button in that section writes a zip to the DESKTOP
// containing a FULL snapshot (no time window, no keyword filtering):
//   dalamud/dalamud.log, dalamud/dalamud.old.log   (read-only + FileShare.ReadWrite: Dalamud holds
//                                                   the file open and keeps writing)
//   app/*.json                                     (this plugin's config; *.bak-* excluded)
//   snapshot.txt                                   (version, character/zone, live conditions, a
//                                                   manifest of what was copied and its sizes)
//
// Constraints (learned from AutoPersistentPot's Diagnostics):
//   * never touch Dalamud APIs off the main thread: the snapshot string is built by StartPack()
//     (UI thread) and the rest runs in Task.Run;
//   * stream-copy the log, never ReadAllBytes (it can be 100 MB);
//   * build into a temp directory first, so the desktop never gets a half-written zip;
//   * the button cannot stay "packing" forever: the background side clears the flag in finally.
internal static class DiagnosticsPack
{
    private const string Prefix = "relicable_diag_";

    private sealed class PackResult
    {
        public bool Success;
        public string Status = string.Empty;
    }

    private static readonly object ResultLock = new();
    private static PackResult? _pending;

    // Injected once from the main thread (Plugin ctor). The background thread only reads this string.
    private static string _configDir = string.Empty;

    public static bool IsPackaging { get; private set; }
    public static string StatusText { get; private set; } = string.Empty;

    public static void ProvideConfigDir(string dir)
    {
        if (!string.IsNullOrEmpty(dir))
            _configDir = dir;
    }

    // Must be called on the main thread (reads the live game state for snapshot.txt).
    public static void StartPack()
    {
        if (IsPackaging)
            return;
        IsPackaging = true;
        StatusText = "打包中…";
        var snapshot = BuildSnapshot();
        Task.Run(() => Run(snapshot));
    }

    // Called every frame from Plugin.OnUpdate: consumes the result on the main thread.
    public static void PollResult()
    {
        PackResult? result;
        lock (ResultLock)
        {
            result = _pending;
            _pending = null;
        }
        if (result == null)
            return;
        try
        {
            IsPackaging = false;
            StatusText = result.Status;
            if (result.Success)
            {
                Plugin.Log.Information($"[诊断] {result.Status}");
                RevealInExplorer(result.Status);
            }
            else
            {
                Plugin.Log.Warning($"[诊断] 打包失败：{result.Status}");
            }
        }
        catch
        {
            // Never let the result handler break the framework tick.
        }
    }

    private static void Run(string snapshot)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string tempRoot = Path.Combine(Path.GetTempPath(), Prefix + stamp);
        var manifest = new List<(string Status, long Source, long Copied, string Path, string Note)>();
        try
        {
            Directory.CreateDirectory(tempRoot);
            string? dalamudDir = ResolveDalamudDir();
            string? pluginDir = ResolvePluginConfigDir();

            if (dalamudDir != null)
            {
                CopyOne(Path.Combine(dalamudDir, "dalamud.log"),
                        Path.Combine(tempRoot, "dalamud", "dalamud.log"), manifest);
                CopyOne(Path.Combine(dalamudDir, "dalamud.old.log"),
                        Path.Combine(tempRoot, "dalamud", "dalamud.old.log"), manifest);
            }
            else
            {
                manifest.Add(("跳过(定位不到 Dalamud 目录)", -1, -1, "dalamud/*", string.Empty));
            }

            if (pluginDir != null)
            {
                foreach (var file in SafeEnumerate(pluginDir, "*"))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains(".bak-", StringComparison.OrdinalIgnoreCase)
                        || name.Contains(".bak_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        && !name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                        continue;
                    CopyOne(file, Path.Combine(tempRoot, "app", name), manifest);
                }

                // The movement trace lives next to the config, not inside Relicable.json. Flush
                // pending entries before copying so the bundle contains the latest lines.
                DiagnosticsTrace.Flush();
                var tracePath = DiagnosticsTrace.TraceFilePath;
                if (!string.IsNullOrEmpty(tracePath) && File.Exists(tracePath))
                    CopyOne(tracePath, Path.Combine(tempRoot, "app", "logs", "relicable-trace.log"), manifest);
                else
                    manifest.Add(("跳过(无trace文件)", -1, -1, "app/logs/relicable-trace.log", string.Empty));

                // The live trace rotates to .1 at 8MB; include the previous part too, otherwise a
                // long debug session loses exactly the lines that led up to the rotation.
                var previousTracePath = tracePath + ".1";
                if (!string.IsNullOrEmpty(tracePath) && File.Exists(previousTracePath))
                    CopyOne(previousTracePath, Path.Combine(tempRoot, "app", "logs", "relicable-trace.log.1"), manifest);
            }
            else
            {
                manifest.Add(("跳过(定位不到插件配置目录)", -1, -1, "app/*", string.Empty));
            }

            var sb = new StringBuilder();
            sb.AppendLine(snapshot);
            sb.AppendLine("---- 文件清单 ----");
            sb.AppendLine("状态\t源字节\t实拷\t包内路径\t备注");
            foreach (var (status, source, copied, path, note) in manifest)
                sb.AppendLine($"{status}\t{source}\t{copied}\t{path}\t{note}");
            File.WriteAllText(Path.Combine(tempRoot, "snapshot.txt"), sb.ToString(), new UTF8Encoding(false));

            string zipPath = BuildZipPath(stamp);
            ZipFile.CreateFromDirectory(tempRoot, zipPath, CompressionLevel.Optimal, false);

            int ok = manifest.Count(m => m.Status.StartsWith("OK", StringComparison.Ordinal));
            int bad = manifest.Count - ok;
            string size = SafeFileSize(zipPath);
            Publish(true, $"完成：{zipPath}（{size}，{ok} 个文件" +
                          (bad > 0 ? $"，{bad} 个未收录" : string.Empty) + "）");
        }
        catch (Exception ex)
        {
            Publish(false, ex.GetType().Name + " / " + ex.Message);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
            IsPackaging = false;
        }
    }

    private static void Publish(bool success, string status)
    {
        lock (ResultLock)
        {
            _pending = new PackResult { Success = success, Status = status };
        }
    }

    private static string BuildSnapshot()
    {
        var sb = new StringBuilder();
        sb.AppendLine("生成时刻\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("机器名\t" + Environment.MachineName);
        sb.AppendLine("插件版本\t" + Plugin.PluginInterface.Manifest.AssemblyVersion);
        try
        {
            var p = Plugin.ObjectTable.LocalPlayer;
            // Deliberately NO character name: the snapshot is meant to be shared, and the name is the
            // player's in-game identity. Job/level/zone/position are enough to diagnose a run.
            sb.AppendLine("职业等级\t" + (p == null ? "-" : $"{p.ClassJob.Value.Abbreviation} {p.Level}"));
            sb.AppendLine("区域\t" + Plugin.ClientState.TerritoryType);
            sb.AppendLine("坐标\t" + (p?.Position.ToString() ?? "-"));
        }
        catch (Exception ex)
        {
            sb.AppendLine("游戏状态读取失败\t" + ex.Message);
        }
        try
        {
            sb.AppendLine("条件\t" +
                          $"mounted={Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Mounted]} " +
                          $"inFlight={Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InFlight]} " +
                          $"inCombat={Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]} " +
                          $"boundByDuty={Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty]} " +
                          $"casting={Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Casting]}");
        }
        catch
        {
            // Conditions unavailable at the title screen: keep the rest.
        }
        return sb.ToString();
    }

    // Read-only + FileShare.ReadWrite: Dalamud holds dalamud.log open and keeps appending, so a plain
    // read throws. Stream it (the file can be 100 MB). "源字节 ≠ 实拷字节" means it was rolled while
    // reading and may be truncated.
    private static void CopyOne(string source, string dest,
        List<(string Status, long Source, long Copied, string Path, string Note)> manifest)
    {
        if (!File.Exists(source))
        {
            manifest.Add(("跳过(不存在)", -1, -1, Relativize(dest), string.Empty));
            return;
        }
        long sourceBytes;
        try { sourceBytes = new FileInfo(source).Length; }
        catch { sourceBytes = -1; }
        try
        {
            var dir = Path.GetDirectoryName(dest);
            if (dir != null)
                Directory.CreateDirectory(dir);
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                long copied = output.Length;
                manifest.Add((sourceBytes >= 0 && copied != sourceBytes ? "OK(可能被轮转)" : "OK",
                    sourceBytes, copied, Relativize(dest), string.Empty));
            }
        }
        catch (Exception ex)
        {
            manifest.Add(("错误", sourceBytes, -1, Relativize(dest),
                ex.GetType().Name + ": " + ex.Message));
        }
    }

    private static string BuildZipPath(string stamp)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (string.IsNullOrEmpty(desktop))
            desktop = Path.GetTempPath();
        string candidate = Path.Combine(desktop, Prefix + stamp + ".zip");
        int n = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(desktop, Prefix + stamp + "-" + n++ + ".zip");
        return candidate;
    }

    // Walk up from the plugin config dir until a directory containing dalamud.log is found. The
    // config dir is ...\XIVLauncherCN\pluginConfigs\Relicable\, so the log lives two levels up.
    private static string? ResolveDalamudDir()
    {
        var p = ResolvePluginConfigDir();
        for (var i = 0; i < 5 && p != null; i++)
        {
            if (File.Exists(Path.Combine(p, "dalamud.log")))
                return p;
            var parent = Directory.GetParent(p)?.FullName;
            if (parent == null || parent == p)
                break;
            p = parent;
        }
        return null;
    }

    private static string? ResolvePluginConfigDir()
        => !string.IsNullOrEmpty(_configDir) && Directory.Exists(_configDir) ? _configDir : null;

    private static IEnumerable<string> SafeEnumerate(string dir, string pattern)
    {
        try { return Directory.GetFiles(dir, pattern); }
        catch { return Array.Empty<string>(); }
    }

    private static string Relativize(string fullPath)
    {
        var idx = fullPath.IndexOf(Prefix, StringComparison.Ordinal);
        if (idx < 0)
            return Path.GetFileName(fullPath);
        var after = fullPath[idx..];
        var sep = after.IndexOfAny(new[] { '\\', '/' });
        return sep < 0 ? after : after[(sep + 1)..].Replace('\\', '/');
    }

    private static string SafeFileSize(string path)
    {
        try
        {
            double mb = new FileInfo(path).Length / 1048576.0;
            return mb >= 1.0 ? mb.ToString("F1") + "MB" : (mb * 1024.0).ToString("F0") + "KB";
        }
        catch { return "?"; }
    }

    private static void RevealInExplorer(string status)
    {
        // StatusText is "完成：<path>（...）"; reveal the path on success.
        var start = status.IndexOf("：", StringComparison.Ordinal);
        var end = status.IndexOf("（", StringComparison.Ordinal);
        if (start < 0 || end <= start)
            return;
        string path = status[(start + 1)..end];
        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            psi.ArgumentList.Add("/select,");
            psi.ArgumentList.Add(path);
            Process.Start(psi);
        }
        catch
        {
            // Reveal is best-effort; the path is in StatusText.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            // A leftover temp directory is harmless.
        }
    }
}
