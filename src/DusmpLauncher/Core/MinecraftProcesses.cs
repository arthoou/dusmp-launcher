using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DusmpLauncher.Core;

/// <summary>
/// Tells a running Minecraft apart from every other Java program on the machine.
///
/// Files must not change under a game that has them open, but an IDE, a Gradle
/// daemon or a game server is no reason to refuse. A process whose arguments
/// cannot be read still counts as the game, since that is the safe mistake.
/// </summary>
public static class MinecraftProcesses
{
    private static readonly string[] ClientMarkers =
    {
        "net.minecraft.client.main.Main",
        "net.minecraft.launchwrapper.Launch",
        "cpw.mods.bootstraplauncher.BootstrapLauncher",
        "cpw.mods.modlauncher.Launcher",
        "net.minecraftforge.bootstrap.ForgeBootstrap",
        "net.fabricmc.loader.impl.launch.knot.KnotClient",
        "net.fabricmc.loader.launch.knot.KnotClient",
        "org.quiltmc.loader.impl.launch.knot.KnotClient",
        // These launchers hand the real arguments to their wrapper over stdin.
        "org.prismlauncher.EntryPoint",
        "org.polymc.EntryPoint",
        "org.multimc.EntryPoint",
        "--accessToken",
        "--assetsDir",
        "-Dminecraft.launcher.brand",
    };

    /// <summary>Modded servers start through the same bootstrap as the client.</summary>
    private static readonly string[] ServerMarkers = { "--launchTarget neoforgeserver", "--launchTarget forgeserver" };

    public static bool IsRunning()
    {
        foreach (var name in new[] { "java", "javaw" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                    if (ReadCommandLine(process) is not { } arguments || IsMinecraft(arguments)) return true;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return false;
    }

    /// <summary>The running client whose command line the caller recognizes as its own, with when it started.</summary>
    public static (string Arguments, DateTimeOffset Started)? FindClient(Func<string, bool> mine)
    {
        foreach (var name in new[] { "java", "javaw" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    if (ReadCommandLine(process) is not { Length: > 0 } arguments || !IsMinecraft(arguments) || !mine(arguments)) continue;
                    try { return (arguments, new DateTimeOffset(process.StartTime)); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return (arguments, DateTimeOffset.Now); }
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return null;
    }

    public static bool IsMinecraft(string arguments) =>
        ClientMarkers.Any(marker => arguments.Contains(marker, StringComparison.Ordinal))
        && !ServerMarkers.Any(marker => arguments.Contains(marker, StringComparison.Ordinal));

    /// <summary>Empty when the process has already gone, null when it cannot be read.</summary>
    public static string? ReadCommandLine(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindowsCommandLine(process.Id);
            if (OperatingSystem.IsMacOS()) return ReadMacCommandLine(process.Id);
            if (!OperatingSystem.IsLinux()) return null;
            return File.ReadAllText($"/proc/{process.Id}/cmdline").Replace('\0', ' ');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            try { return process.HasExited ? "" : null; }
            catch (Exception inner) when (inner is InvalidOperationException or Win32Exception) { return null; }
        }
    }

    // macOS has no /proc, and ps is the one tool that reads another process's arguments.
    private static string? ReadMacCommandLine(int processId)
    {
        var start = new System.Diagnostics.ProcessStartInfo("/bin/ps") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-ww");
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("args=");
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var ps = Process.Start(start);
        if (ps is null) return null;
        var output = ps.StandardOutput.ReadToEnd().Trim();
        if (!ps.WaitForExit(3000)) { try { ps.Kill(); } catch (InvalidOperationException) { } return null; }
        // ps prints nothing for a process that has already gone, which is not a game.
        return ps.ExitCode == 0 ? output : "";
    }

    private const uint QueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    /// <summary>Windows caps a command line at 32767 characters; this holds that and its header.</summary>
    private const int CommandLineBufferBytes = 70_000;

    private static string? ReadWindowsCommandLine(int processId)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(CommandLineBufferBytes);
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, CommandLineBufferBytes, out _) != 0) return null;

            // UNICODE_STRING: byte length first, the pointer at the next aligned slot.
            var length = (ushort)Marshal.ReadInt16(buffer);
            return length == 0 ? null : Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), length / 2);
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int size, out int returned);
}
