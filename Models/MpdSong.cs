using System;

namespace AvaloniaMpdClient.Models;

public class MpdSong
{
    public string File { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty; // インターネットラジオ局名 (ICY Name)
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public double Duration { get; set; }
    public int Pos { get; set; }
    public int Id { get; set; }

    public bool IsStream =>
        File.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        File.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title))
                return Title;
            if (!string.IsNullOrWhiteSpace(Name))
                return Name;
            if (IsStream)
                return File;
            return System.IO.Path.GetFileName(File);
        }
    }

    public string DisplayArtist
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Artist))
                return Artist;
            if (IsStream && !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(Title))
                return $"📻 {Name}";
            return IsStream ? "📻 Internet Radio" : "Unknown Artist";
        }
    }

    public string DurationFormatted =>
        Duration > 0 ? TimeSpan.FromSeconds(Duration).ToString(@"mm\:ss") : (IsStream ? "LIVE" : "00:00");
}
