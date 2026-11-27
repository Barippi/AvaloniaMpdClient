using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaMpdClient.Models;

namespace AvaloniaMpdClient.Services;

public record MpdDirectoryEntry(string Name, string FullPath, bool IsDirectory, bool IsPlaylist, string SubText);

/// <summary>
/// 生NetworkStreamベースの非同期MPDクライアント（TCP / UNIXドメインソケット両対応）
/// - MPDの connection_timeout (デフォルト60秒) によるコマンド用ソケット切断を防ぐため 25秒間隔で ping を送信
/// - 万が一ソケットが切れた場合は EOF を検知して自動的にコマンド用チャンネルを再接続してリトライ
/// </summary>
public class MpdClient : IAsyncDisposable
{
    private string _lastEndpoint = "127.0.0.1";
    private int _lastPort = 6600;

    private Socket? _cmdSocket;
    private NetworkStream? _cmdStream;
    private readonly SemaphoreSlim _cmdLock = new(1, 1);

    private Socket? _idleSocket;
    private NetworkStream? _idleStream;
    private CancellationTokenSource? _sessionCts;

    public bool IsConnected => _cmdSocket?.Connected == true && _idleSocket?.Connected == true;

    public event Action<string>? SubsystemChanged;
    public event Action<string>? Disconnected;

    public async Task ConnectAsync(string hostOrSocketPath, int port = 6600)
    {
        await DisconnectAsync();

        _lastEndpoint = hostOrSocketPath;
        _lastPort = port;

        try
        {
            (_cmdSocket, _cmdStream) = await OpenChannelAsync(hostOrSocketPath, port);
            (_idleSocket, _idleStream) = await OpenChannelAsync(hostOrSocketPath, port);

            _sessionCts = new CancellationTokenSource();
            var token = _sessionCts.Token;

            _ = Task.Run(() => IdleLoopAsync(token));
            _ = Task.Run(() => KeepAliveLoopAsync(token));
        }
        catch
        {
            await DisconnectAsync();
            throw;
        }
    }

    private static async Task<(Socket Socket, NetworkStream Stream)> OpenChannelAsync(string hostOrSocketPath, int port)
    {
        Socket socket;
        if (hostOrSocketPath.StartsWith('/'))
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(hostOrSocketPath));
        }
        else
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            await socket.ConnectAsync(hostOrSocketPath, port);
        }

        var stream = new NetworkStream(socket, ownsSocket: true);
        var banner = await ReadRawLineAsync(stream);
        if (banner == null || !banner.StartsWith("OK MPD"))
        {
            stream.Dispose();
            throw new InvalidDataException($"Invalid MPD banner: {banner}");
        }

        return (socket, stream);
    }

    private async Task ReconnectCmdChannelAsync()
    {
        _cmdStream?.Dispose();
        _cmdStream = null;
        _cmdSocket = null;

        (_cmdSocket, _cmdStream) = await OpenChannelAsync(_lastEndpoint, _lastPort);
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(25));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_cmdStream == null) break;

                await _cmdLock.WaitAsync(ct);
                try
                {
                    if (_cmdStream == null) break;
                    try
                    {
                        await WriteLineAsync(_cmdStream, "ping", ct);
                        await ReadUntilOkStrictAsync(_cmdStream, ct);
                    }
                    catch
                    {
                        await ReconnectCmdChannelAsync();
                    }
                }
                finally
                {
                    _cmdLock.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
        }
    }

    private async Task<T> ExecuteOnCmdChannelAsync<T>(Func<NetworkStream, Task<T>> operation)
    {
        if (_cmdStream == null)
            throw new InvalidOperationException("MPD is not connected.");

        await _cmdLock.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (_cmdStream == null)
                    await ReconnectCmdChannelAsync();

                try
                {
                    return await operation(_cmdStream!);
                }
                catch (Exception ex) when (attempt == 0 && (ex is IOException or SocketException or EndOfStreamException))
                {
                    await ReconnectCmdChannelAsync();
                }
            }

            throw new IOException("MPD command channel disconnected.");
        }
        finally
        {
            _cmdLock.Release();
        }
    }

    public async Task<Dictionary<string, string>> SendCommandAsync(string command)
    {
        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            await WriteLineAsync(stream, command);
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            while (true)
            {
                var line = await ReadRawLineAsync(stream);
                if (line == null)
                    throw new EndOfStreamException("Connection closed before OK.");
                if (line == "OK")
                    break;
                if (line.StartsWith("ACK "))
                    throw new Exception($"MPD Error: {line}");

                int sep = line.IndexOf(':');
                if (sep > 0)
                {
                    string key = line[..sep].Trim();
                    string val = line[(sep + 1)..].Trim();
                    result[key] = val;
                }
            }

            return result;
        });
    }

    public async Task<MpdStatus> GetStatusAsync()
    {
        var dict = await SendCommandAsync("status");
        var status = new MpdStatus
        {
            State = dict.GetValueOrDefault("state", "stop"),
            Repeat = dict.GetValueOrDefault("repeat", "0") == "1",
            Random = dict.GetValueOrDefault("random", "0") == "1",
            Consume = dict.GetValueOrDefault("consume", "0") == "1",
            Single = dict.GetValueOrDefault("single", "0") == "1"
        };

        if (dict.TryGetValue("volume", out var volStr) && int.TryParse(volStr, out var vol))
            status.Volume = Math.Clamp(vol, 0, 100);

        if (dict.TryGetValue("elapsed", out var elStr) && double.TryParse(elStr, CultureInfo.InvariantCulture, out var el))
            status.Elapsed = el;

        if (dict.TryGetValue("duration", out var durStr) && double.TryParse(durStr, CultureInfo.InvariantCulture, out var dur))
            status.Duration = dur;

        if (dict.TryGetValue("song", out var songStr) && int.TryParse(songStr, out var songPos))
            status.SongPos = songPos;

        return status;
    }

    public async Task<MpdSong?> GetCurrentSongAsync()
    {
        var dict = await SendCommandAsync("currentsong");
        if (!dict.ContainsKey("file"))
            return null;

        return ParseSongDictionary(dict);
    }

    public async Task<List<MpdDirectoryEntry>> ListDirectoryAsync(string directoryUri = "")
    {
        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            string cmd = string.IsNullOrEmpty(directoryUri)
                ? "lsinfo"
                : $"lsinfo \"{EscapeArgument(directoryUri)}\"";

            await WriteLineAsync(stream, cmd);

            var entries = new List<MpdDirectoryEntry>();
            string? currentType = null;
            string? currentUri = null;
            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void FlushCurrent()
            {
                if (currentUri == null) return;
                string baseName = GetBaseName(currentUri);

                if (currentType == "directory")
                {
                    entries.Add(new MpdDirectoryEntry(baseName, currentUri, true, false, string.Empty));
                }
                else if (currentType == "playlist")
                {
                    entries.Add(new MpdDirectoryEntry(baseName, currentUri, false, true, "Playlist"));
                }
                else if (currentType == "file")
                {
                    string title = meta.GetValueOrDefault("Title", string.Empty);
                    string displayName = string.IsNullOrWhiteSpace(title) ? baseName : title;
                    string artist = meta.GetValueOrDefault("Artist", string.Empty);
                    entries.Add(new MpdDirectoryEntry(displayName, currentUri, false, false, artist));
                }
            }

            while (true)
            {
                var line = await ReadRawLineAsync(stream);
                if (line == null)
                    throw new EndOfStreamException("Connection closed during lsinfo.");
                if (line == "OK")
                    break;
                if (line.StartsWith("ACK "))
                    throw new Exception($"MPD Error: {line}");

                int sep = line.IndexOf(':');
                if (sep <= 0) continue;

                string key = line[..sep].Trim();
                string val = line[(sep + 1)..].Trim();

                if (key.Equals("directory", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("file", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("playlist", StringComparison.OrdinalIgnoreCase))
                {
                    FlushCurrent();
                    currentType = key.ToLowerInvariant();
                    currentUri = val;
                    meta.Clear();
                }
                else
                {
                    meta[key] = val;
                }
            }

            FlushCurrent();
            return entries;
        });
    }

    public async Task EnqueueUriAsync(string uri, bool replaceAndPlay = false, bool isPlaylistFile = false)
    {
        await ExecuteOnCmdChannelAsync(async stream =>
        {
            string escaped = EscapeArgument(uri);
            string addCmd = isPlaylistFile ? $"load \"{escaped}\"" : $"add \"{escaped}\"";

            if (replaceAndPlay)
            {
                await WriteLineAsync(stream, "command_list_begin");
                await WriteLineAsync(stream, "clear");
                await WriteLineAsync(stream, addCmd);
                await WriteLineAsync(stream, "play");
                await WriteLineAsync(stream, "command_list_end");
            }
            else
            {
                await WriteLineAsync(stream, addCmd);
            }

            await ReadUntilOkStrictAsync(stream);
            return true;
        });
    }

    public async Task EnqueueMultipleUrisAsync(IEnumerable<string> uris, bool replaceAndPlay = false)
    {
        await ExecuteOnCmdChannelAsync(async stream =>
        {
            await WriteLineAsync(stream, "command_list_begin");
            if (replaceAndPlay)
            {
                await WriteLineAsync(stream, "clear");
            }

            foreach (var uri in uris)
            {
                if (!string.IsNullOrWhiteSpace(uri))
                {
                    await WriteLineAsync(stream, $"add \"{EscapeArgument(uri.Trim())}\"");
                }
            }

            if (replaceAndPlay)
            {
                await WriteLineAsync(stream, "play");
            }
            await WriteLineAsync(stream, "command_list_end");

            await ReadUntilOkStrictAsync(stream);
            return true;
        });
    }

    public async Task ImportUrisAsStoredPlaylistAsync(string playlistName, IEnumerable<string> uris, bool overwrite = true)
    {
        await ExecuteOnCmdChannelAsync(async stream =>
        {
            string escapedName = EscapeArgument(playlistName);

            if (overwrite)
            {
                await WriteLineAsync(stream, $"rm \"{escapedName}\"");
                while (true)
                {
                    var line = await ReadRawLineAsync(stream);
                    if (line == null)
                        throw new EndOfStreamException("Connection closed during rm.");
                    if (line == "OK" || line.StartsWith("ACK "))
                        break;
                }
            }

            await WriteLineAsync(stream, "command_list_begin");
            foreach (var uri in uris)
            {
                if (!string.IsNullOrWhiteSpace(uri))
                {
                    await WriteLineAsync(stream, $"playlistadd \"{escapedName}\" \"{EscapeArgument(uri.Trim())}\"");
                }
            }
            await WriteLineAsync(stream, "command_list_end");

            await ReadUntilOkStrictAsync(stream);
            return true;
        });
    }

    public async Task<List<MpdPlaylistInfo>> ListStoredPlaylistsAsync()
    {
        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            await WriteLineAsync(stream, "listplaylists");
            var list = new List<MpdPlaylistInfo>();
            MpdPlaylistInfo? current = null;

            while (true)
            {
                var line = await ReadRawLineAsync(stream);
                if (line == null)
                    throw new EndOfStreamException("Connection closed during listplaylists.");
                if (line == "OK")
                    break;
                if (line.StartsWith("ACK "))
                    throw new Exception($"MPD Error: {line}");

                int sep = line.IndexOf(':');
                if (sep <= 0) continue;

                string key = line[..sep].Trim();
                string val = line[(sep + 1)..].Trim();

                if (key.Equals("playlist", StringComparison.OrdinalIgnoreCase))
                {
                    current = new MpdPlaylistInfo { Name = val };
                    list.Add(current);
                }
                else if (key.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase) && current != null)
                {
                    current.LastModified = val;
                }
            }

            return list;
        });
    }

    public async Task<List<MpdSong>> GetStoredPlaylistContentsAsync(string playlistName)
    {
        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            await WriteLineAsync(stream, $"listplaylistinfo \"{EscapeArgument(playlistName)}\"");
            return await ReadSongListResponseAsync(stream);
        });
    }

    public async Task LoadStoredPlaylistAsync(string playlistName, bool replaceAndPlay = false)
    {
        await EnqueueUriAsync(playlistName, replaceAndPlay, isPlaylistFile: true);
    }

    public async Task SaveQueueAsStoredPlaylistAsync(string playlistName)
    {
        await ExecuteOnCmdChannelAsync(async stream =>
        {
            string escaped = EscapeArgument(playlistName);

            await WriteLineAsync(stream, $"rm \"{escaped}\"");
            while (true)
            {
                var line = await ReadRawLineAsync(stream);
                if (line == null)
                    throw new EndOfStreamException("Connection closed during rm.");
                if (line == "OK" || line.StartsWith("ACK "))
                    break;
            }

            await WriteLineAsync(stream, $"save \"{escaped}\"");
            await ReadUntilOkStrictAsync(stream);
            return true;
        });
    }

    public async Task DeleteStoredPlaylistAsync(string playlistName)
    {
        await SendCommandAsync($"rm \"{EscapeArgument(playlistName)}\"");
    }

    public async Task<List<MpdSong>> GetPlaylistInfoAsync()
    {
        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            await WriteLineAsync(stream, "playlistinfo");
            return await ReadSongListResponseAsync(stream);
        });
    }

    private static async Task<List<MpdSong>> ReadSongListResponseAsync(Stream stream)
    {
        var songs = new List<MpdSong>();
        Dictionary<string, string>? current = null;

        while (true)
        {
            var line = await ReadRawLineAsync(stream);
            if (line == null)
                throw new EndOfStreamException("Connection closed while reading song list.");
            if (line == "OK")
                break;
            if (line.StartsWith("ACK "))
                throw new Exception($"MPD Error: {line}");

            int sep = line.IndexOf(':');
            if (sep <= 0) continue;

            string key = line[..sep].Trim();
            string val = line[(sep + 1)..].Trim();

            if (key.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                if (current != null)
                    songs.Add(ParseSongDictionary(current));
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            if (current != null)
                current[key] = val;
        }

        if (current != null)
            songs.Add(ParseSongDictionary(current));

        return songs;
    }

    private static async Task ReadUntilOkStrictAsync(Stream stream, CancellationToken ct = default)
    {
        while (true)
        {
            var line = await ReadRawLineAsync(stream, ct);
            if (line == null)
                throw new EndOfStreamException("Connection closed before OK.");
            if (line == "OK")
                break;
            if (line.StartsWith("ACK "))
                throw new Exception($"MPD Error: {line}");
        }
    }

    public async Task<byte[]?> GetArtworkAsync(string songUri)
    {
        if (_cmdStream == null || string.IsNullOrWhiteSpace(songUri))
            return null;

        if (songUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            songUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        return await ExecuteOnCmdChannelAsync(async stream =>
        {
            var data = await FetchBinaryCommandInternalAsync(stream, "readpicture", songUri);
            if (data != null && data.Length > 0)
                return data;

            return await FetchBinaryCommandInternalAsync(stream, "albumart", songUri);
        });
    }

    private static async Task<byte[]?> FetchBinaryCommandInternalAsync(Stream stream, string commandName, string songUri)
    {
        string escapedUri = EscapeArgument(songUri);
        using var buffer = new MemoryStream();
        int offset = 0;
        int totalSize = -1;

        while (true)
        {
            await WriteLineAsync(stream, $"{commandName} \"{escapedUri}\" {offset}");

            int chunkSize = 0;
            while (true)
            {
                string? line = await ReadRawLineAsync(stream);
                if (line == null)
                    throw new EndOfStreamException("Connection closed during artwork transfer.");
                if (line.StartsWith("ACK "))
                    return null;

                if (line == "OK")
                    break;

                if (line.StartsWith("size: "))
                    totalSize = int.Parse(line["size: ".Length..]);
                else if (line.StartsWith("binary: "))
                {
                    chunkSize = int.Parse(line["binary: ".Length..]);
                    break;
                }
            }

            if (chunkSize == 0)
                break;

            byte[] chunk = new byte[chunkSize];
            await stream.ReadExactlyAsync(chunk);
            await buffer.WriteAsync(chunk);

            await ReadRawLineAsync(stream);
            string? okLine = await ReadRawLineAsync(stream);
            if (okLine != "OK")
                throw new InvalidDataException($"Unexpected response after binary chunk: {okLine}");

            offset += chunkSize;
            if (totalSize >= 0 && offset >= totalSize)
                break;
        }

        return buffer.Length > 0 ? buffer.ToArray() : null;
    }

    private async Task IdleLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _idleStream != null)
            {
                await WriteLineAsync(_idleStream, "idle", ct);
                while (true)
                {
                    var line = await ReadRawLineAsync(_idleStream, ct);
                    if (line == null)
                    {
                        Disconnected?.Invoke("Connection closed by server.");
                        return;
                    }
                    if (line == "OK")
                        break;

                    if (line.StartsWith("changed: "))
                    {
                        string subsystem = line["changed: ".Length..].Trim();
                        SubsystemChanged?.Invoke(subsystem);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Disconnected?.Invoke(ex.Message);
        }
    }

    private static MpdSong ParseSongDictionary(Dictionary<string, string> dict)
    {
        var song = new MpdSong
        {
            File = dict.GetValueOrDefault("file", string.Empty),
            Title = dict.GetValueOrDefault("Title", string.Empty),
            Name = dict.GetValueOrDefault("Name", string.Empty),
            Artist = dict.GetValueOrDefault("Artist", string.Empty),
            Album = dict.GetValueOrDefault("Album", string.Empty)
        };

        if (dict.TryGetValue("duration", out var durStr) && double.TryParse(durStr, CultureInfo.InvariantCulture, out var dur))
            song.Duration = dur;
        else if (dict.TryGetValue("Time", out var timeStr) && double.TryParse(timeStr, CultureInfo.InvariantCulture, out var time))
            song.Duration = time;

        if (dict.TryGetValue("Pos", out var posStr) && int.TryParse(posStr, out var pos))
            song.Pos = pos;

        if (dict.TryGetValue("Id", out var idStr) && int.TryParse(idStr, out var id))
            song.Id = id;

        return song;
    }

    private static string EscapeArgument(string arg) => arg.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string GetBaseName(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx >= 0 ? path[(idx + 1)..] : path;
    }

    private static async Task WriteLineAsync(Stream stream, string command, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(command + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<string?> ReadRawLineAsync(Stream stream, CancellationToken ct = default)
    {
        var bytes = new List<byte>(128);
        var singleByte = new byte[1];

        while (true)
        {
            int read = await stream.ReadAsync(singleByte, ct);
            if (read == 0)
                return bytes.Count > 0 ? Encoding.UTF8.GetString(bytes.ToArray()) : null;

            if (singleByte[0] == (byte)'\n')
                break;

            bytes.Add(singleByte[0]);
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    public async Task DisconnectAsync()
    {
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;

        _cmdStream?.Dispose();
        _cmdStream = null;
        _cmdSocket = null;

        _idleStream?.Dispose();
        _idleStream = null;
        _idleSocket = null;

        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _cmdLock.Dispose();
    }
}
