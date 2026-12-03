using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using DusmpLauncher.Core;

namespace DusmpLauncher.Background;

/// <summary>
/// One-line commands between the launcher window and the background agent.
/// Named pipes exist on both systems and are limited to the current user.
/// </summary>
public static class LocalChannel
{
    public static string AgentName(LauncherPaths paths) => Name("agent", paths);
    public static string WindowName(LauncherPaths paths) => Name("window", paths);

    // The data folder is part of the name so separate installs never talk to each other.
    private static string Name(string role, LauncherPaths paths) =>
        $"dusmp-{role}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(paths.Root))))[..16].ToLowerInvariant()}";

    /// <summary>The answer, or null when nobody is listening.</summary>
    public static string? Send(string name, string command, int timeoutMs = 1500)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(timeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(command);
            var answer = reader.ReadLineAsync();
            return answer.Wait(timeoutMs) ? answer.Result : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or AggregateException)
        {
            return null;
        }
    }

    public static IDisposable Serve(string name, Func<string, string> handle)
    {
        var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (IOException ex)
                {
                    Console.Error.WriteLine($"channel {name}: {ex.Message}");
                    try { await Task.Delay(1000, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    continue;
                }
                _ = Task.Run(() => Answer(pipe, handle));
            }
        });
        return new Stopper(stop);
    }

    private static async Task Answer(NamedPipeServerStream pipe, Func<string, string> handle)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                if (await reader.ReadLineAsync().ConfigureAwait(false) is { } command)
                    await writer.WriteLineAsync(handle(command.Trim())).ConfigureAwait(false);
            }
            catch (IOException) { }
        }
    }

    private sealed class Stopper(CancellationTokenSource stop) : IDisposable
    {
        public void Dispose() { stop.Cancel(); }
    }
}
