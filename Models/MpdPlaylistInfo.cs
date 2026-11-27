namespace AvaloniaMpdClient.Models;

/// <summary>
/// MPDサーバー上の保存済みプレイリスト（playlist_directory内のm3u/m3u8）情報
/// </summary>
public class MpdPlaylistInfo
{
    public string Name { get; set; } = string.Empty;
    public string LastModified { get; set; } = string.Empty;
}
