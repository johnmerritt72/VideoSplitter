using System.Diagnostics;
using System.Text;

namespace VideoSplitter.Core;

internal sealed record ProcessResult(int ExitCode, string ErrorTail);

internal static class ProcessRunner
{
    private const int ErrorTailLines = 30;

    /// <summary>
    /// Runs a console process without a window, streaming stdout/stderr lines to the callbacks.
    /// Cancelling kills the whole process tree immediately.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string exe,
        IEnumerable<string> args,
        Action<string>? onStdOut,
        Action<string>? onStdErr,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var errTail = new Queue<string>();
        var gate = new object();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null) onStdOut?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (gate)
            {
                errTail.Enqueue(e.Data);
                while (errTail.Count > ErrorTailLines) errTail.Dequeue();
            }
            onStdErr?.Invoke(e.Data);
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new VideoSplitterException($"Could not start {Path.GetFileName(exe)}: {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Kill synchronously on cancel so nothing is left running even if the app is closing.
        using (ct.Register(() => KillQuietly(process)))
        {
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillQuietly(process);
                throw;
            }
        }

        process.WaitForExit(); // flush remaining async output
        ct.ThrowIfCancellationRequested();

        string tail;
        lock (gate) tail = string.Join(Environment.NewLine, errTail);
        return new ProcessResult(process.ExitCode, tail);
    }

    private static void KillQuietly(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already exited or access denied; nothing more we can do.
        }
    }
}
