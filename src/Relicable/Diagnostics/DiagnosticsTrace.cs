using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;

namespace Relicable.Diagnostics;

// Bounded movement/diagnostic trace. Debug-only: Record() is a no-op unless DebugLog is on.
//
// The ring lives in memory (20000 entries). A background timer appends only entries with a
// sequence greater than the last persisted one, so a flush can never duplicate a line. The file
// lives under the plugin config directory:
//
//   <ConfigDirectory>\logs\relicable-trace.log
//
// It is intentionally NOT part of Relicable.json: config is for settings, not a growing log.
// The DiagnosticsPack copies the trace file (and Dalamud's own logs) into the zip.
internal static class DiagnosticsTrace
{
    private const int Capacity = 20_000;
    private const int FlushIntervalMs = 10_000;
    // The in-memory ring is bounded; keep the on-disk file bounded too. One rotated backup is
    // enough for a debug session, and the sequence keeps increasing across the rotation.
    private const long MaxTraceBytes = 8 * 1024 * 1024;

    private sealed class Entry
    {
        public long Seq;
        public DateTime Time;
        public string Caller = string.Empty;
        public Vector3? From;
        public Vector3? Dest;
        public float Distance;
        public bool RequestedFly;
        public bool Mounted;
        public bool InFlight;
        public bool PathfindInProgress;
        public bool PathRunning;
        public string AreaFlags = string.Empty;
        public string Note = string.Empty;
    }

    private static readonly object Sync = new();
    private static readonly Queue<Entry> Ring = new();
    private static long _sequence;
    private static long _lastWrittenSequence;
    private static string _configDir = string.Empty;
    private static string _tracePath = string.Empty;
    private static string _sessionHeader = string.Empty;
    private static Timer? _timer;
    private static bool _headerNeeded = true;
    private static long _lastErrorLog;
    private static string _lastSignature = string.Empty;
    private static long _lastSignatureAt;

    public static bool IsAvailable => !string.IsNullOrEmpty(_tracePath);

    public static string TraceFilePath => _tracePath;

    // Injected from the main thread in the plugin constructor. The timer/header are started on
    // first Record() so a debug-off session never creates a file.
    public static void ProvideConfigDir(string dir)
    {
        if (string.IsNullOrEmpty(dir))
            return;
        lock (Sync)
        {
            _configDir = dir;
            _tracePath = Path.Combine(dir, "logs", "relicable-trace.log");
            var version = string.Empty;
            try { version = Plugin.PluginInterface.Manifest.AssemblyVersion.ToString(); }
            catch { }
            _sessionHeader = $"==== Relicable trace session " +
                $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}" +
                (version.Length > 0 ? $" version {version}" : string.Empty) + " ====\n";

            // Keep the sequence monotonic across plugin reloads. Read the rotated backup too: after
            // a rotation the current file can be empty (or missing), and the last sequence lives in
            // .1 until the next record is flushed.
            _sequence = Math.Max(ReadLastSequence(_tracePath), ReadLastSequence(_tracePath + ".1"));
            _lastWrittenSequence = _sequence;
            _headerNeeded = !File.Exists(_tracePath) || new FileInfo(_tracePath).Length == 0;
        }
    }

    public static void Record(
        string caller,
        Vector3? from,
        Vector3? dest,
        float distance,
        bool requestedFly,
        bool mounted,
        bool inFlight,
        bool pathfindInProgress,
        bool pathRunning,
        string areaFlags,
        string note)
    {
        if (!DebugLog.On || string.IsNullOrEmpty(_configDir))
            return;

        EnsureStarted();
        lock (Sync)
        {
            // vnav Stop is often called twice in one tick (lifecycle + controller). Identical
            // decisions within a short window are not useful and would look like duplicate writes.
            var signature = string.Join('|',
                caller, Vec(from), Vec(dest), distance.ToString("F1", CultureInfo.InvariantCulture),
                requestedFly, mounted, inFlight, pathfindInProgress, pathRunning,
                areaFlags ?? string.Empty, note ?? string.Empty);
            var now = Environment.TickCount64;
            if (signature == _lastSignature && now - _lastSignatureAt < 250)
                return;
            _lastSignature = signature;
            _lastSignatureAt = now;

            if (Ring.Count >= Capacity)
                Ring.Dequeue();

            Ring.Enqueue(new Entry
            {
                Seq = ++_sequence,
                Time = DateTime.Now,
                Caller = caller,
                From = from,
                Dest = dest,
                Distance = distance,
                RequestedFly = requestedFly,
                Mounted = mounted,
                InFlight = inFlight,
                PathfindInProgress = pathfindInProgress,
                PathRunning = pathRunning,
                AreaFlags = areaFlags ?? string.Empty,
                Note = note ?? string.Empty,
            });
        }
    }

    // Best-effort append of all entries not persisted yet. Safe to call from the packer thread.
    // One lock covers both the pending snapshot and the write so timer/packer flushes cannot
    // append the same sequence twice.
    public static void Flush()
    {
        lock (Sync)
        {
            if (string.IsNullOrEmpty(_tracePath))
                return;

            var pending = new List<Entry>();
            foreach (var e in Ring)
                if (e.Seq > _lastWrittenSequence)
                    pending.Add(e);
            if (pending.Count == 0 && !_headerNeeded)
                return;

            try
            {
                var dir = Path.GetDirectoryName(_tracePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                // Rotate before appending so the live trace cannot grow without bound. Keep one
                // backup for the prior session; the new file gets a fresh session header.
                if (File.Exists(_tracePath) && new FileInfo(_tracePath).Length > MaxTraceBytes)
                {
                    File.Move(_tracePath, _tracePath + ".1", overwrite: true);
                    _headerNeeded = true;
                }

                var sb = new StringBuilder();
                if (_headerNeeded || !File.Exists(_tracePath) || new FileInfo(_tracePath).Length == 0)
                    sb.Append(_sessionHeader);

                foreach (var e in pending)
                    sb.Append(Format(e)).Append('\n');

                if (sb.Length > 0)
                {
                    using var stream = new FileStream(_tracePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                    writer.Write(sb.ToString());
                }

                _headerNeeded = false;
                foreach (var e in pending)
                    if (e.Seq > _lastWrittenSequence)
                        _lastWrittenSequence = e.Seq;
            }
            catch (Exception ex)
            {
                // Log at most once a minute; a failing trace must never affect gameplay.
                var now = Environment.TickCount64;
                if (now - _lastErrorLog > 60_000)
                {
                    _lastErrorLog = now;
                    try { DebugLog.Warn($"Trace write failed: {ex.GetType().Name}: {ex.Message}"); }
                    catch { }
                }
            }
        }
    }

    public static void Shutdown()
    {
        lock (Sync)
        {
            _timer?.Dispose();
            _timer = null;
        }
        Flush();
    }

    private static void EnsureStarted()
    {
        if (_timer != null || string.IsNullOrEmpty(_tracePath))
            return;
        lock (Sync)
        {
            if (_timer != null)
                return;
            _timer = new Timer(_ => Flush(), null, FlushIntervalMs, FlushIntervalMs);
        }
    }

    // Read the last persisted sequence so a plugin reload continues the numbering instead of
    // restarting at 1 (which looked like duplicate trace rows).
    private static long ReadLastSequence(string path)
    {
        try
        {
            if (!File.Exists(path))
                return 0;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0)
                return 0;
            var start = Math.Max(0, stream.Length - 8192);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var text = reader.ReadToEnd();
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("====", StringComparison.Ordinal))
                    continue;
                var tab = line.IndexOf('\t');
                if (tab > 0 && long.TryParse(line[..tab], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var seq))
                    return seq;
            }
        }
        catch
        {
            // A corrupt/partial file must not stop the trace.
        }
        return 0;
    }

    private static string Format(Entry e)
    {
        return string.Join('\t',
            e.Seq.ToString(CultureInfo.InvariantCulture),
            e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            Clean(e.Caller),
            Vec(e.From),
            Vec(e.Dest),
            e.Distance.ToString("F1", CultureInfo.InvariantCulture),
            e.RequestedFly ? "fly" : "ground",
            e.Mounted ? "mounted" : "onFoot",
            e.InFlight ? "inFlight" : "grounded",
            e.PathfindInProgress ? "pending" : "idle",
            e.PathRunning ? "running" : "stopped",
            Clean(e.AreaFlags),
            Clean(e.Note));
    }

    private static string Vec(Vector3? v)
        => v is { } p
            ? string.Format(CultureInfo.InvariantCulture, "{0:F3},{1:F3},{2:F3}", p.X, p.Y, p.Z)
            : "-";

    private static string Clean(string s)
        => string.IsNullOrEmpty(s) ? "-" : s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
