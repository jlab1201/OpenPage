using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace OpenPage.Services;

/// <summary>
/// The app's diagnostic log: Logs\openpage.log in the data folder (Trace listener, warnings and errors only, capped at
/// about 1 MB with one older file kept as openpage.1.log), plus a small in-memory list of recent actions for crash logs.
/// Never throws.
/// </summary>
public static class Log
{
    public const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Queue<string> Recent = new();
    private const int MaxRecent = 40;
    private static RollingFileListener _listener;

    public static string Folder => Path.Combine(AppData.Folder, "Logs");
    public static string FilePath => Path.Combine(Folder, "openpage.log");

    /// <summary>Version string shown in crash logs and About ("1.0.0 (built 2026-10-05)").</summary>
    public static string Version =>
        typeof(Log).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Log).Assembly.GetName().Version?.ToString() ?? "?";

    /// <summary>Starts writing Trace warnings and errors to Logs\openpage.log (call once the data folder is known).</summary>
    public static void Init()
    {
        lock (Gate)
        {
            if (_listener != null) return;
            try
            {
                Directory.CreateDirectory(Folder);
                _listener = new RollingFileListener(FilePath, MaxBytes) { Filter = new EventTypeFilter(SourceLevels.Warning) };
                Trace.Listeners.Add(_listener);
                Trace.AutoFlush = true;
            }
            catch
            {
                _listener = null; // logging is best-effort (read-only media etc.)
            }
        }
    }

    public static void Warn(string message) { Remember("warning: " + FirstLine(message)); Safe(() => Trace.TraceWarning(message)); }
    public static void Error(string message) { Remember("error: " + FirstLine(message)); Safe(() => Trace.TraceError(message)); }

    private static string FirstLine(string s)
    {
        s = (s ?? "").Split('\n')[0].TrimEnd('\r');
        return s.Length > 200 ? s[..200] + "..." : s;
    }

    public static void Error(string context, Exception ex) => Error($"{context}: {ex}");

    /// <summary>Records a user action (command or button name, never document text) for the next crash log.</summary>
    public static void Action(string what)
    {
        if (string.IsNullOrWhiteSpace(what)) return;
        Remember(what);
    }

    public static string[] RecentActions()
    {
        lock (Recent) return Recent.ToArray();
    }

    private static void Remember(string what)
    {
        lock (Recent)
        {
            Recent.Enqueue($"{DateTime.Now:HH:mm:ss} {what}");
            while (Recent.Count > MaxRecent) Recent.Dequeue();
        }
    }

    private static void Safe(Action a)
    {
        try { a(); } catch { }
    }

    /// <summary>Appends "time level message" lines; when the file passes the cap it becomes openpage.1.log.</summary>
    private sealed class RollingFileListener : TraceListener
    {
        private readonly string _path;
        private readonly long _max;
        private readonly StringBuilder _pending = new();

        public RollingFileListener(string path, long max) : base("OpenPageFile")
        {
            _path = path;
            _max = max;
        }

        public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string message)
        {
            if (Filter != null && !Filter.ShouldTrace(cache, source, type, id, message, null, null, null)) return;
            WriteEntry($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {type,-11} {message}");
        }

        public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string format, params object[] args) =>
            TraceEvent(cache, source, type, id, args == null || args.Length == 0 ? format : string.Format(format, args));

        // Plain Trace.Write/WriteLine (no level) are collected into lines and logged as "Message".
        public override void Write(string message)
        {
            lock (_pending) _pending.Append(message);
        }

        public override void WriteLine(string message)
        {
            string line;
            lock (_pending)
            {
                _pending.Append(message);
                line = _pending.ToString();
                _pending.Clear();
            }
            if (Filter == null) WriteEntry($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {"Message",-11} {line}");
        }

        private void WriteEntry(string line)
        {
            lock (Gate)
            {
                try
                {
                    var info = new FileInfo(_path);
                    if (info.Exists && info.Length > _max)
                    {
                        var old = Path.Combine(info.DirectoryName!, Path.GetFileNameWithoutExtension(_path) + ".1.log");
                        File.Move(_path, old, overwrite: true);
                    }
                    File.AppendAllText(_path, line.Replace("\r\n", "\n").Replace("\n", Environment.NewLine + "    ") + Environment.NewLine);
                }
                catch
                {
                    // never let logging break the app
                }
            }
        }
    }
}
