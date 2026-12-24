using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using MC2CheckerGui.Core;

namespace MC2CheckerGui.Services;

public sealed class LogFileService : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly Channel<LogCommand> _channel = Channel.CreateUnbounded<LogCommand>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _workerTask;

    private readonly record struct LogCommand(bool IsReplaceLastLine, string Line);

    public LogFileService()
    {
        _workerTask = Task.Run(async () =>
        {
            CleanupOldLogs();
            await ProcessQueueAsync().ConfigureAwait(false);
        });
    }

    private static string GetTodayLogPath() => Path.Combine(AppPaths.LogsDir, $"{DateTime.Now:yyyy-MM-dd}.log");

    public void EnqueueAppend(string formattedLine) => _channel.Writer.TryWrite(new LogCommand(false, formattedLine));

    public void EnqueueReplaceLastLine(string formattedLine) => _channel.Writer.TryWrite(new LogCommand(true, formattedLine));

    public void WriteFatalSync(string formattedLine)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            File.AppendAllText(GetTodayLogPath(), formattedLine + Environment.NewLine, Utf8NoBom);
        }
        catch { }
    }

    public List<string> LoadRecentLines(int maxLines = 3000)
    {
        var result = new List<string>(maxLines);
        try
        {
            if (!Directory.Exists(AppPaths.LogsDir)) return result;
            var files = Directory.GetFiles(AppPaths.LogsDir, "*.log");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            for (int i = files.Length - 1; i >= 0 && result.Count < maxLines; i--)
            {
                var lines = File.ReadAllLines(files[i], Utf8NoBom);
                for (int j = lines.Length - 1; j >= 0 && result.Count < maxLines; j--)
                {
                    if (!string.IsNullOrWhiteSpace(lines[j]))
                        result.Add(lines[j]);
                }
            }
            result.Reverse();
        }
        catch { }
        return result;
    }

    public void ClearAllLogs()
    {
        try
        {
            if (!Directory.Exists(AppPaths.LogsDir)) return;
            foreach (var file in Directory.GetFiles(AppPaths.LogsDir, "*.log"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(AppPaths.LogsDir)) return;
            var cutoff = DateTime.Today.AddDays(-30);
            foreach (var file in Directory.GetFiles(AppPaths.LogsDir, "*.log"))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (DateTime.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var cmd in _channel.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                string path = GetTodayLogPath();
                if (!cmd.IsReplaceLastLine)
                {
                    File.AppendAllText(path, cmd.Line + Environment.NewLine, Utf8NoBom);
                }
                else
                {
                    ReplaceLastLine(path, cmd.Line);
                }
            }
            catch { }
        }
    }

    private static void ReplaceLastLine(string path, string newLine)
    {
        if (!File.Exists(path))
        {
            File.AppendAllText(path, newLine + Environment.NewLine, Utf8NoBom);
            return;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        long len = fs.Length;
        if (len == 0)
        {
            byte[] data = Utf8NoBom.GetBytes(newLine + Environment.NewLine);
            fs.Write(data);
            return;
        }

        const int ChunkSize = 8192;
        byte[] buf = new byte[ChunkSize];
        long pos = len;
        bool skippedTrailingNewline = false;
        long lineStartPos = 0;

        while (pos > 0)
        {
            int toRead = (int)Math.Min(ChunkSize, pos);
            pos -= toRead;
            fs.Seek(pos, SeekOrigin.Begin);
            int read = fs.Read(buf, 0, toRead);

            for (int i = read - 1; i >= 0; i--)
            {
                byte b = buf[i];
                if (!skippedTrailingNewline && (b == '\n' || b == '\r'))
                    continue;
                skippedTrailingNewline = true;

                if (b == '\n')
                {
                    lineStartPos = pos + i + 1;
                    pos = 0;
                    break;
                }
            }
        }

        fs.Seek(lineStartPos, SeekOrigin.Begin);
        fs.SetLength(lineStartPos);
        byte[] replacement = Utf8NoBom.GetBytes(newLine + Environment.NewLine);
        fs.Write(replacement);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await Task.WhenAny(_workerTask, Task.Delay(800)).ConfigureAwait(false);
    }
}