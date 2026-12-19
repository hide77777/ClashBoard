using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

public static class MrsConverterService
{
    public static readonly TimeSpan ConvertTimeout = TimeSpan.FromSeconds(30);

    public static async Task<List<string>> ConvertMrsToEntriesAsync(
        string mihomoExePath,
        byte[] mrsBytes,
        string? behaviorHint,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mihomoExePath) || !File.Exists(mihomoExePath))
            throw new FileNotFoundException("mihomo.exe not found", mihomoExePath);

        string tempDir = Path.Combine(Path.GetTempPath(), $"mc2_mrs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string inFile = Path.Combine(tempDir, "input.mrs");
        string outFile = Path.Combine(tempDir, "output.txt");

        try
        {
            await File.WriteAllBytesAsync(inFile, mrsBytes, ct);

            string[] behaviors = string.Equals(behaviorHint, "domain", StringComparison.OrdinalIgnoreCase)
                ? ["domain"]
                : string.Equals(behaviorHint, "ipcidr", StringComparison.OrdinalIgnoreCase)
                    ? ["ipcidr"]
                    : ["domain", "ipcidr"];

            Exception? lastEx = null;
            foreach (string behavior in behaviors)
            {
                try
                {
                    if (File.Exists(outFile)) File.Delete(outFile);
                    await RunConvertAsync(mihomoExePath, behavior, inFile, outFile, ct);
                    if (File.Exists(outFile))
                    {
                        var lines = new List<string>();
                        foreach (string raw in await File.ReadAllLinesAsync(outFile, Encoding.UTF8, ct))
                        {
                            string trimmed = raw.Trim();
                            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                                continue;
                            lines.Add(trimmed);
                        }
                        return lines;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            throw lastEx ?? new InvalidOperationException("Failed to convert .mrs ruleset.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task RunConvertAsync(string mihomoExePath, string behavior, string inFile, string outFile, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ConvertTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = mihomoExePath,
            Arguments = $"convert-ruleset {behavior} mrs \"{inFile}\" \"{outFile}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo.exe");
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"mihomo convert-ruleset timed out ({(int)ConvertTimeout.TotalSeconds}s).");
        }

        if (proc.ExitCode != 0)
        {
            string err = await proc.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException($"mihomo convert-ruleset failed ({proc.ExitCode}): {err}");
        }
    }
}

