using System.Collections.Concurrent;
using System.Text;

namespace Naruto.Server.Infra;

/// <summary>
/// 线程安全日志：后台线程顺序写控制台 (及可选文件)，调用方不阻塞。时间只用于观测
/// </summary>
public static class Log
{
    public enum Level { Debug, Info, Warn, Error }

    private static readonly BlockingCollection<string> Queue = new BlockingCollection<string>(new ConcurrentQueue<string>(), 100000);
    private static Thread _writer;
    private static StreamWriter _file;
    public static Level MinLevel = Level.Info;

    public static void Start(string file)
    {
        if (_writer != null) return;
        if (!string.IsNullOrEmpty(file))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            _file = new StreamWriter(file, append: true, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        }
        _writer = new Thread(() =>
        {
            foreach (string line in Queue.GetConsumingEnumerable())
            {
                Console.Out.Write(line);
                _file?.Write(line);
            }
        }) { IsBackground = true, Name = "log" };
        _writer.Start();
    }

    /// <summary>写完队列中的日志 (退出前调用)</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        Queue.CompleteAdding();
        _writer?.Join(timeoutMs);
        Console.Out.Flush();
    }

    public static void Debug(string tag, string msg) => Write(Level.Debug, tag, msg);
    public static void Info(string tag, string msg) => Write(Level.Info, tag, msg);
    public static void Warn(string tag, string msg) => Write(Level.Warn, tag, msg);
    public static void Error(string tag, string msg) => Write(Level.Error, tag, msg);

    public static void Write(Level level, string tag, string msg)
    {
        if (level < MinLevel) return;
        string lv = level switch { Level.Debug => "DBG", Level.Info => "INF", Level.Warn => "WRN", _ => "ERR" };
        string line = $"{DateTime.Now:HH:mm:ss.fff} {lv} [{tag}] {msg}\n";
        if (_writer == null || Queue.IsAddingCompleted) { Console.Out.Write(line); return; }
        Queue.TryAdd(line);
    }
}
