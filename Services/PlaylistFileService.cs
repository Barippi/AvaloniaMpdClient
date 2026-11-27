using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AvaloniaMpdClient.Models;

namespace AvaloniaMpdClient.Services;

public record ParsedPlaylistEntry(string Uri, string? Title);

/// <summary>
/// ローカルの .m3u / .m3u8 ファイルのパースおよびエクスポート（UTF-8 BOMなし）を行います
/// </summary>
public static class PlaylistFileService
{
    public static List<ParsedPlaylistEntry> ParseM3uFile(string filePath)
    {
        var entries = new List<ParsedPlaylistEntry>();
        var lines = File.ReadAllLines(filePath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        string? pendingTitle = null;

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                int commaIdx = line.IndexOf(',');
                if (commaIdx >= 0 && commaIdx + 1 < line.Length)
                {
                    pendingTitle = line[(commaIdx + 1)..].Trim();
                }
                continue;
            }

            if (line.StartsWith('#'))
                continue;

            string normalizedUri = (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                ? line
                : line.Replace('\\', '/');

            entries.Add(new ParsedPlaylistEntry(normalizedUri, pendingTitle));
            pendingTitle = null;
        }

        return entries;
    }

    public static void SaveM3uFile(string filePath, IEnumerable<MpdSong> songs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");

        foreach (var song in songs)
        {
            int durationSec = song.Duration > 0 ? (int)Math.Round(song.Duration) : -1;
            string label = song.IsStream
                ? song.DisplayTitle
                : $"{song.DisplayArtist} - {song.DisplayTitle}";

            sb.AppendLine($"#EXTINF:{durationSec},{label}");
            sb.AppendLine(song.File);
        }

        File.WriteAllText(filePath, sb.ToString().Replace("\r\n", "\n"), new UTF8Encoding(false));
    }
}
