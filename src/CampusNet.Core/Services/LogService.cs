using System.Text;

namespace CampusNet.Core.Services;

public sealed class LogService
{
    private const int MaxLines = 1000;
    private const long MaxFileBytes = 512 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _gate = new();
    private readonly LinkedList<string> _ring = new();
    private bool _console;
    private bool _dirEnsured;

    public string FilePath { get; }
    public event Action<string>? LineLogged;

    public LogService(string filePath)
    {
        FilePath = filePath;
    }

    public void SetConsole(bool enabled)
    {
        lock (_gate) _console = enabled;
    }

    public void Info(string msg) => Write("INFO ", msg);
    public void Ok(string msg) => Write("OK   ", msg);
    public void Warn(string msg) => Write("WARN ", msg);
    public void Error(string msg) => Write("ERROR", msg);

    private void Write(string level, string msg)
    {
        var safeMsg = (msg ?? "").Replace('\r', ' ').Replace('\n', ' ');
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {safeMsg}";
        bool writeConsole;
        lock (_gate)
        {
            writeConsole = _console;
            _ring.AddLast(line);
            if (_ring.Count > MaxLines) _ring.RemoveFirst();
            AppendToFile(line);
        }
        if (writeConsole)
        {
            try { Console.WriteLine(line); } catch { }
        }
        var handlers = LineLogged;
        if (handlers is not null)
        {
            foreach (Action<string> handler in handlers.GetInvocationList())
            {
                try { handler(line); } catch { }
            }
        }
    }

    private void AppendToFile(string line)
    {
        try
        {
            if (!_dirEnsured)
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                _dirEnsured = true;
            }
            var fi = new FileInfo(FilePath);
            if (fi.Exists && fi.Length > MaxFileBytes)
            {
                var backup = FilePath + ".1";
                File.Move(FilePath, backup, overwrite: true);
            }
            File.AppendAllText(FilePath, line + Environment.NewLine, Utf8NoBom);
        }
        catch
        {
            _dirEnsured = false;
            // 日志写盘失败不能影响联网守护
        }
    }

    public IReadOnlyList<string> Tail(int count = 200)
    {
        if (count <= 0) return [];
        lock (_gate)
        {
            if (_ring.Count == 0 && File.Exists(FilePath))
            {
                try
                {
                    var fileLines = File.ReadAllLines(FilePath);
                    return fileLines.TakeLast(count).ToList();
                }
                catch { }
            }
            return _ring.TakeLast(count).ToList();
        }
    }
}
