using System.Text;
using System.Threading.Channels;

namespace LlamaManager.Infrastructure;

public sealed class ServerLogWriter
{
    private const long MaxBytes = 50L * 1024 * 1024;
    private readonly string directory;
    private readonly string session = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8];
    private readonly Channel<string> lines = Channel.CreateBounded<string>(new BoundedChannelOptions(20000)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task pump;
    private long dropped;
    private string? currentPath;

    public event Action<string>? WriteFailed;
    public string? CurrentPath => Volatile.Read(ref currentPath);

    public ServerLogWriter(string directory)
    {
        this.directory = directory;
        pump = Task.Run(PumpAsync);
    }

    public void Append(string line)
    {
        if (!lines.Writer.TryWrite(line)) Interlocked.Increment(ref dropped);
    }

    public async Task CompleteAsync()
    {
        lines.Writer.TryComplete();
        await pump.ConfigureAwait(false);
    }

    private async Task PumpAsync()
    {
        StreamWriter? writer = null;
        int part = 0;
        long bytes = 0;
        try
        {
            Directory.CreateDirectory(directory);
            await foreach (var line in lines.Reader.ReadAllAsync())
            {
                var entry = line + Environment.NewLine;
                var length = Encoding.UTF8.GetByteCount(entry);
                if (writer == null || bytes + length > MaxBytes)
                {
                    if (writer != null) await writer.DisposeAsync();
                    string file = Path.Combine(directory, $"server-{session}-{++part:D3}.log");
                    var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 65536, true);
                    writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
                    Volatile.Write(ref currentPath, file);
                    bytes = 0;
                }
                long skipped = Interlocked.Exchange(ref dropped, 0);
                if (skipped > 0) await writer.WriteLineAsync($"[MyLlamaCPP] 日志队列已丢弃 {skipped} 行。");
                await writer.WriteAsync(entry);
                bytes += length;
                if (!lines.Reader.TryPeek(out _)) await writer.FlushAsync();
            }
            long remaining = Interlocked.Exchange(ref dropped, 0);
            if (remaining > 0 && writer != null) await writer.WriteLineAsync($"[MyLlamaCPP] 日志队列已丢弃 {remaining} 行。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Writer.TryComplete(ex);
            WriteFailed?.Invoke(ex.Message);
        }
        finally { if (writer != null) await writer.DisposeAsync(); }
    }
}
