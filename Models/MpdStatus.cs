namespace AvaloniaMpdClient.Models;

public class MpdStatus
{
    public string State { get; set; } = "stop";
    public int Volume { get; set; } = 50;
    public double Elapsed { get; set; }
    public double Duration { get; set; }
    public int SongPos { get; set; } = -1;
    public bool Repeat { get; set; }
    public bool Random { get; set; }
    public bool Consume { get; set; }
    public bool Single { get; set; }
}
