using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DamageMeter;

/// <summary>
/// Per-session JSONL combat log. One file per session, written to
/// {configDir}/combat_logs/{sessionId}.jsonl. Each line is a JSON event:
///   {"t":millis,"e":"use",...}     — player pressed a button (UseAction hook)
///   {"t":millis,"e":"effect",...}  — ActionEffect server result
///   {"t":millis,"e":"tick",...}    — DoT/HoT tick (ActorControl)
///   {"t":millis,"e":"death",...}   — party member died
///   {"t":millis,"e":"log"/"chat"}  — diagnostic copies of game log lines
///   {"t":millis,"e":"meta",...}    — session header at file start
/// All events share `t` = milliseconds since session start.
///
/// Retention: only the newest <c>keep</c> logs stay in combat_logs/ (default 10,
/// Configuration.CombatLogKeep). A log the user chooses to keep is moved to
/// combat_logs/saved/, which is never pruned. Before this existed the folder
/// reached 15,984 files / 6.3 GB.
/// </summary>
public sealed class CombatLog : IDisposable
{
    private readonly object       _gate = new();
    private          StreamWriter? _writer;
    private          DateTime     _origin;
    private readonly string       _dir;
    private readonly string       _savedDir;
    private          bool         _keepCurrentOnClose;

    public string? CurrentPath { get; private set; }

    public CombatLog(string configDir)
    {
        _dir      = Path.Combine(configDir, "combat_logs");
        _savedDir = Path.Combine(_dir, "saved");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_savedDir);
    }

    public static string FileNameFor(string sessionId) => MakeSafeName(sessionId) + ".jsonl";

    /// <summary>Deletes all but the newest <paramref name="keep"/> unsaved logs.
    /// Never touches saved/ or the log currently being written.</summary>
    public (int Files, long Bytes) Prune(int keep)
    {
        int files = 0; long bytes = 0;
        string? current;
        lock (_gate) current = CurrentPath;
        var logs = new DirectoryInfo(_dir).GetFiles("*.jsonl", SearchOption.TopDirectoryOnly)
            .Where(f => current == null || !string.Equals(f.FullName, Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();
        // The open log counts toward the limit.
        var allowed = Math.Max(0, keep - (current != null ? 1 : 0));
        foreach (var f in logs.Skip(allowed))
        {
            try
            {
                var len = f.Length;
                f.Delete();
                files++;
                bytes += len;
            }
            catch { /* locked or already gone — next prune gets it */ }
        }
        return (files, bytes);
    }

    /// <summary>Move a session's log into saved/ so it is never pruned. If it is
    /// the log being written right now, it is moved when the fight ends.</summary>
    public string KeepLog(string sessionId)
    {
        var name = FileNameFor(sessionId);
        var src  = Path.Combine(_dir, name);
        lock (_gate)
        {
            if (CurrentPath != null && string.Equals(Path.GetFullPath(CurrentPath), Path.GetFullPath(src), StringComparison.OrdinalIgnoreCase))
            {
                _keepCurrentOnClose = true;
                return "pending";   // still being written
            }
        }
        if (File.Exists(Path.Combine(_savedDir, name))) return "already";
        if (!File.Exists(src)) return "missing";
        File.Move(src, Path.Combine(_savedDir, name));
        return "saved";
    }

    public bool IsKept(string sessionId)
    {
        var name = FileNameFor(sessionId);
        lock (_gate)
            if (_keepCurrentOnClose && CurrentPath != null
                && string.Equals(Path.GetFileName(CurrentPath), name, StringComparison.OrdinalIgnoreCase))
                return true;
        return File.Exists(Path.Combine(_savedDir, name));
    }

    public bool HasLog(string sessionId)
    {
        var name = FileNameFor(sessionId);
        return File.Exists(Path.Combine(_dir, name)) || File.Exists(Path.Combine(_savedDir, name));
    }

    public void StartSession(string sessionId, DateTime startUtc, string metaJson)
    {
        lock (_gate)
        {
            CloseLocked();
            _origin = startUtc;
            var safe = MakeSafeName(sessionId);
            CurrentPath = Path.Combine(_dir, safe + ".jsonl");
            _writer = new StreamWriter(new FileStream(
                CurrentPath, FileMode.Create, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false));
            WriteLineLocked("{\"t\":0,\"e\":\"meta\"," + metaJson + "}");
        }
    }

    public void EndSession()
    {
        lock (_gate) CloseLocked();
    }

    public void Write(string eventJson)
    {
        lock (_gate)
        {
            if (_writer == null) return;
            var t = (long)(DateTime.UtcNow - _origin).TotalMilliseconds;
            WriteLineLocked("{\"t\":" + t + "," + eventJson + "}");
        }
    }

    private void WriteLineLocked(string line)
    {
        try { _writer!.WriteLine(line); _writer.Flush(); }
        catch { /* swallow — never crash the game on log write */ }
    }

    private void CloseLocked()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        if (_keepCurrentOnClose && CurrentPath != null)
        {
            try
            {
                var dst = Path.Combine(_savedDir, Path.GetFileName(CurrentPath));
                if (!File.Exists(dst)) File.Move(CurrentPath, dst);
            }
            catch { /* keep it in place rather than lose it */ }
        }
        _keepCurrentOnClose = false;
        CurrentPath = null;
    }

    private static string MakeSafeName(string id)
    {
        var sb = new StringBuilder(id.Length);
        foreach (var c in id)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        return sb.ToString();
    }

    public void Dispose() => EndSession();

    // ── JSON helpers (no Newtonsoft dependency for hot path) ──────────────────
    public static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 2);
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':  sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n");  break;
                case '\r': sb.Append("\\r");  break;
                case '\t': sb.Append("\\t");  break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
