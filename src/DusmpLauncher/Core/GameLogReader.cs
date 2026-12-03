using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DusmpLauncher.Core;

/// <summary>A piece of the current game log, for the log window.</summary>
/// <param name="File">Log being read, or null when there is none yet.</param>
/// <param name="Offset">Where the next read continues.</param>
/// <param name="Text">New output, readable and with credentials removed.</param>
/// <param name="Reset">True when this is a different game session, so older text should go.</param>
public sealed record GameLogChunk(string? File, long Offset, string Text, bool Reset);

/// <summary>Incremental reader over the newest <c>game-*.log</c>.</summary>
public static class GameLogReader
{
    private const int TailBytes = 1024 * 1024;
    private const int MaxChunkBytes = 256 * 1024;

    private static readonly Regex XmlEvent = new(
        """<log4j:Event logger="(?<logger>[^"]*)" timestamp="(?<time>\d+)" level="(?<level>\w+)" thread="(?<thread>[^"]*)">\s*<log4j:Message><!\[CDATA\[(?<message>.*?)\]\]></log4j:Message>\s*(?:<log4j:Throwable><!\[CDATA\[(?<throwable>.*?)\]\]></log4j:Throwable>\s*)?</log4j:Event>\s*""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Jwt = new(@"eyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_-]+){0,2}", RegexOptions.CultureInvariant);

    public static GameLogChunk Read(string logsDirectory, string? file, long offset)
    {
        var latest = Directory.Exists(logsDirectory)
            ? new DirectoryInfo(logsDirectory).EnumerateFiles("game-*.log").OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault()
            : null;
        if (latest is null) return new(null, 0, "", file is not null);

        var sameSession = string.Equals(latest.Name, file, StringComparison.Ordinal);
        try
        {
            using var stream = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // A session's file starts over when the launcher rotates it, which
            // shows up here as a position past the end.
            var start = sameSession ? (offset <= stream.Length ? Math.Max(0, offset) : 0) : Math.Max(0, stream.Length - TailBytes);
            stream.Position = start;

            var buffer = new byte[(int)Math.Min(MaxChunkBytes, stream.Length - start)];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = stream.Read(buffer, count, buffer.Length - count);
                if (read == 0) break;
                count += read;
            }

            ReadOnlySpan<byte> data = buffer.AsSpan(0, count);
            var skip = !sameSession && start > 0 ? FirstCompleteLine(data) : 0;
            var end = CompleteLength(data, buffer.Length == MaxChunkBytes);
            if (end <= skip) return new(latest.Name, start + skip, "", !sameSession);

            var text = Encoding.UTF8.GetString(data[skip..end]).TrimStart('﻿');
            return new(latest.Name, start + end, Readable(text), !sameSession);
        }
        catch (IOException)
        {
            return new(latest.Name, sameSession ? offset : 0, "", !sameSession);
        }
    }

    /// <summary>After a jump into the middle of the file: where whole output begins.</summary>
    private static int FirstCompleteLine(ReadOnlySpan<byte> data)
    {
        var line = data.IndexOf((byte)'\n') + 1;
        var open = data.IndexOf("<log4j:Event"u8);
        var close = data.IndexOf("</log4j:Event>"u8);
        return close >= 0 && (open < 0 || close < open) ? close + "</log4j:Event>".Length : line;
    }

    /// <summary>Stops at the last whole line, and before an event still being written.</summary>
    private static int CompleteLength(ReadOnlySpan<byte> data, bool full)
    {
        var end = data.LastIndexOf((byte)'\n') + 1;
        var open = data[..end].LastIndexOf("<log4j:Event"u8);
        var close = data[..end].LastIndexOf("</log4j:Event>"u8);
        return open > close && (open > 0 || !full) ? open : end;
    }

    private static string Readable(string text)
    {
        var plain = XmlEvent.Replace(text, match =>
        {
            var time = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(match.Groups["time"].Value, CultureInfo.InvariantCulture))
                .ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var thrown = match.Groups["throwable"].Success ? match.Groups["throwable"].Value : "";
            return $"[{time}] [{match.Groups["thread"].Value}/{match.Groups["level"].Value}] [{match.Groups["logger"].Value}]: {match.Groups["message"].Value.TrimEnd()}\n{thrown}";
        });
        return Jwt.Replace(plain, "[hidden]");
    }
}
