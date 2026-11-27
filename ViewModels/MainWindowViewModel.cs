using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaMpdClient.Models;
using AvaloniaMpdClient.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaMpdClient.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly MpdClient _mpd = new();
    private readonly DispatcherTimer _progressTimer;
    private readonly Stopwatch _syncStopwatch = new();
    private double _baseElapsedSeconds;
    private string? _lastSongUri;
    private bool _isSyncingFromServer;

    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private int _port = 6600;
    [ObservableProperty] private string _connectionStatus = "未接続";
    [ObservableProperty] private bool _isConnected;

    [ObservableProperty] private string _trackTitle = "No Track";
    [ObservableProperty] private string _trackArtist = "-";
    [ObservableProperty] private string _trackAlbum = "";
    [ObservableProperty] private Bitmap? _albumArt;

    [ObservableProperty] private string _playbackState = "stop";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _elapsedSeconds;
    [ObservableProperty] private double _durationSeconds = 1;
    [ObservableProperty] private int _volume = 50;

    // 再生オプション状態 (repeat / random / consume)
    [ObservableProperty] private bool _isRepeat;
    [ObservableProperty] private bool _isRandom;
    [ObservableProperty] private bool _isConsume;

    // プレイリスト・ラジオ追加用入力プロパティ
    [ObservableProperty] private string _newPlaylistName = string.Empty;
    [ObservableProperty] private MpdPlaylistInfo? _selectedStoredPlaylist;
    [ObservableProperty] private string _radioUrl = string.Empty;

    public ObservableCollection<LibraryNode> LibraryNodes { get; } = new();
    public ObservableCollection<MpdPlaylistInfo> StoredPlaylists { get; } = new();
    public ObservableCollection<MpdSong> StoredPlaylistTracks { get; } = new();
    public ObservableCollection<MpdSong> Queue { get; } = new();

    public string PlayPauseLabel => IsPlaying ? "⏸ 一時停止" : "▶ 再生";
    public string ElapsedFormatted => TimeSpan.FromSeconds(ElapsedSeconds).ToString(@"mm\:ss");
    public string DurationFormatted => DurationSeconds > 0 ? TimeSpan.FromSeconds(DurationSeconds).ToString(@"mm\:ss") : "LIVE";

    public MainWindowViewModel()
    {
        _mpd.SubsystemChanged += OnSubsystemChanged;
        _mpd.Disconnected += reason =>
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsConnected = false;
                IsPlaying = false;
                PlaybackState = "stop";
                _syncStopwatch.Reset();
                ConnectionStatus = $"切断: {reason}";
            });
        };

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) =>
        {
            if (!IsPlaying) return;

            double current = _baseElapsedSeconds + _syncStopwatch.Elapsed.TotalSeconds;
            if (DurationSeconds > 0 && current > DurationSeconds)
            {
                current = DurationSeconds;
            }

            ElapsedSeconds = current;
        };
        _progressTimer.Start();
    }

    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayPauseLabel));
    partial void OnElapsedSecondsChanged(double value) => OnPropertyChanged(nameof(ElapsedFormatted));
    partial void OnDurationSecondsChanged(double value) => OnPropertyChanged(nameof(DurationFormatted));

    partial void OnVolumeChanged(int value)
    {
        if (_isSyncingFromServer || !IsConnected) return;
        _ = SendSafeCommandAsync($"setvol {value}");
    }

    partial void OnIsRepeatChanged(bool value)
    {
        if (_isSyncingFromServer || !IsConnected) return;
        _ = SendSafeCommandAsync($"repeat {(value ? 1 : 0)}");
    }

    partial void OnIsRandomChanged(bool value)
    {
        if (_isSyncingFromServer || !IsConnected) return;
        _ = SendSafeCommandAsync($"random {(value ? 1 : 0)}");
    }

    partial void OnIsConsumeChanged(bool value)
    {
        if (_isSyncingFromServer || !IsConnected) return;
        _ = SendSafeCommandAsync($"consume {(value ? 1 : 0)}");
    }

    partial void OnSelectedStoredPlaylistChanged(MpdPlaylistInfo? value)
    {
        if (value != null)
        {
            NewPlaylistName = value.Name;
            _ = LoadSelectedPlaylistPreviewAsync(value.Name);
        }
        else
        {
            StoredPlaylistTracks.Clear();
        }
    }

    private async Task SendSafeCommandAsync(string command)
    {
        if (!IsConnected) return;
        try
        {
            await _mpd.SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"操作エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        try
        {
            ConnectionStatus = "接続中...";
            await _mpd.ConnectAsync(Host.Trim(), Port);
            IsConnected = true;
            ConnectionStatus = $"接続済み ({Host})";

            await RefreshStatusAndSongAsync();
            await RefreshQueueAsync();
            await RefreshLibraryRootAsync();
            await RefreshStoredPlaylistsAsync();
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnectionStatus = $"接続失敗: {ex.Message}";
        }
    }

    private void OnSubsystemChanged(string subsystem)
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                if (subsystem is "player" or "mixer" or "options")
                    await RefreshStatusAndSongAsync();
                else if (subsystem is "playlist")
                    await RefreshQueueAsync();
                else if (subsystem is "database")
                    await RefreshLibraryRootAsync();
                else if (subsystem is "stored_playlist")
                    await RefreshStoredPlaylistsAsync();
            }
            catch (Exception ex)
            {
                ConnectionStatus = $"同期エラー: {ex.Message}";
            }
        });
    }

    #region ライブラリ（フォルダツリー）

    [RelayCommand]
    private async Task RefreshLibraryRootAsync()
    {
        if (!IsConnected) return;

        try
        {
            var entries = await _mpd.ListDirectoryAsync("");
            LibraryNodes.Clear();

            foreach (var entry in entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenByDescending(e => e.IsPlaylist)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                LibraryNodes.Add(new LibraryNode(
                    entry.Name,
                    entry.FullPath,
                    entry.IsDirectory,
                    LoadNodeChildrenAsync,
                    EnqueueNodeAsync,
                    entry.SubText,
                    isPlaylist: entry.IsPlaylist));
            }
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"ライブラリ読込エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task UpdateDatabaseAsync()
    {
        await SendSafeCommandAsync("update");
        ConnectionStatus = "DBスキャン要求を送信しました";
    }

    private async Task LoadNodeChildrenAsync(LibraryNode parent)
    {
        if (!IsConnected || parent.IsLoaded) return;

        try
        {
            var entries = await _mpd.ListDirectoryAsync(parent.FullPath);
            parent.Children.Clear();

            foreach (var entry in entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenByDescending(e => e.IsPlaylist)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                parent.Children.Add(new LibraryNode(
                    entry.Name,
                    entry.FullPath,
                    entry.IsDirectory,
                    LoadNodeChildrenAsync,
                    EnqueueNodeAsync,
                    entry.SubText,
                    isPlaylist: entry.IsPlaylist));
            }

            parent.IsLoaded = true;
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"フォルダ読込エラー: {ex.Message}";
        }
    }

    public async Task EnqueueNodeAsync(LibraryNode node, bool replaceAndPlay = false)
    {
        if (!IsConnected || node.IsPlaceholder) return;

        try
        {
            await _mpd.EnqueueUriAsync(node.FullPath, replaceAndPlay, node.IsPlaylist);
            ConnectionStatus = replaceAndPlay
                ? $"再生開始: {node.Name}"
                : $"キューに追加: {node.Name}";
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"追加エラー: {ex.Message}";
        }
    }

    #endregion

    #region プレイリスト & インターネットラジオ

    [RelayCommand]
    private async Task RefreshStoredPlaylistsAsync()
    {
        if (!IsConnected) return;
        try
        {
            var currentName = SelectedStoredPlaylist?.Name;
            var list = await _mpd.ListStoredPlaylistsAsync();
            StoredPlaylists.Clear();
            foreach (var item in list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                StoredPlaylists.Add(item);
            }

            if (currentName != null)
            {
                SelectedStoredPlaylist = StoredPlaylists.FirstOrDefault(p => p.Name == currentName);
            }
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"プレイリスト一覧取得エラー: {ex.Message}";
        }
    }

    private async Task LoadSelectedPlaylistPreviewAsync(string name)
    {
        if (!IsConnected) return;
        try
        {
            var tracks = await _mpd.GetStoredPlaylistContentsAsync(name);
            StoredPlaylistTracks.Clear();
            foreach (var t in tracks)
                StoredPlaylistTracks.Add(t);
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"プレイリスト内容取得エラー: {ex.Message}";
        }
    }

    private static string NormalizePlaylistName(string rawName)
    {
        var name = rawName.Trim();
        if (name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            name = name[..^5];
        else if (name.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name;
    }

    [RelayCommand]
    private async Task SaveQueueToServerPlaylistAsync()
    {
        if (!IsConnected) return;
        var name = NormalizePlaylistName(NewPlaylistName);
        if (string.IsNullOrEmpty(name))
        {
            ConnectionStatus = "保存するプレイリスト名を入力してください";
            return;
        }

        try
        {
            await _mpd.SaveQueueAsStoredPlaylistAsync(name);
            ConnectionStatus = $"サーバーにプレイリスト '{name}' (.m3u8) を保存しました";
            await RefreshStoredPlaylistsAsync();
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"プレイリスト保存エラー: {ex.Message}";
        }
    }

    public async Task ImportLocalM3uToStoredPlaylistAsync(string localFilePath)
    {
        if (!IsConnected)
        {
            ConnectionStatus = "MPDサーバーに接続してから登録してください";
            return;
        }

        try
        {
            var entries = PlaylistFileService.ParseM3uFile(localFilePath);
            if (entries.Count == 0)
            {
                ConnectionStatus = "プレイリスト内に有効なURLや曲が見つかりませんでした";
                return;
            }

            var playlistName = string.IsNullOrWhiteSpace(NewPlaylistName)
                ? Path.GetFileNameWithoutExtension(localFilePath)
                : NormalizePlaylistName(NewPlaylistName);

            await _mpd.ImportUrisAsStoredPlaylistAsync(playlistName, entries.Select(e => e.Uri), overwrite: true);
            ConnectionStatus = $"サーバーに '{playlistName}' ({entries.Count}件) を直接登録しました";

            await RefreshStoredPlaylistsAsync();
            SelectedStoredPlaylist = StoredPlaylists.FirstOrDefault(p => p.Name == playlistName);
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"サーバー登録エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoadStoredPlaylistAsync(bool replaceAndPlay)
    {
        if (!IsConnected || SelectedStoredPlaylist == null) return;
        try
        {
            await _mpd.LoadStoredPlaylistAsync(SelectedStoredPlaylist.Name, replaceAndPlay);
            ConnectionStatus = replaceAndPlay
                ? $"プレイリスト再生開始: {SelectedStoredPlaylist.Name}"
                : $"プレイリストをキューに追加: {SelectedStoredPlaylist.Name}";
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"プレイリスト読込エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteStoredPlaylistAsync()
    {
        if (!IsConnected || SelectedStoredPlaylist == null) return;
        try
        {
            var target = SelectedStoredPlaylist.Name;
            await _mpd.DeleteStoredPlaylistAsync(target);
            StoredPlaylistTracks.Clear();
            ConnectionStatus = $"プレイリスト削除: {target}";
            await RefreshStoredPlaylistsAsync();
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"削除エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AddRadioStreamAsync(bool replaceAndPlay)
    {
        if (!IsConnected) return;
        var url = RadioUrl.Trim();
        if (string.IsNullOrEmpty(url))
        {
            ConnectionStatus = "ラジオのストリームURL (http:// または https://) を入力してください";
            return;
        }

        try
        {
            bool isRemoteM3u = url.Split('?')[0].EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ||
                               url.Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

            await _mpd.EnqueueUriAsync(url, replaceAndPlay, isPlaylistFile: isRemoteM3u);
            ConnectionStatus = replaceAndPlay
                ? $"ラジオ再生開始: {url}"
                : $"ラジオをキューに追加: {url}";
            RadioUrl = string.Empty;
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"ラジオ追加エラー: {ex.Message}";
        }
    }

    public async Task ImportLocalM3uFileAsync(string localFilePath, bool replaceAndPlay = false)
    {
        if (!IsConnected)
        {
            ConnectionStatus = "MPDサーバーに接続してからインポートしてください";
            return;
        }

        try
        {
            var entries = PlaylistFileService.ParseM3uFile(localFilePath);
            if (entries.Count == 0)
            {
                ConnectionStatus = "プレイリスト内に有効な曲やURLが見つかりませんでした";
                return;
            }

            await _mpd.EnqueueMultipleUrisAsync(entries.Select(e => e.Uri), replaceAndPlay);
            ConnectionStatus = $"{Path.GetFileName(localFilePath)} から {entries.Count} 件をキューへ追加しました";
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"M3Uインポートエラー: {ex.Message}";
        }
    }

    public void ExportQueueToLocalM3uFile(string localFilePath)
    {
        try
        {
            PlaylistFileService.SaveM3uFile(localFilePath, Queue);
            ConnectionStatus = $"{Path.GetFileName(localFilePath)} に {Queue.Count} 件を保存しました";
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"M3Uエクスポートエラー: {ex.Message}";
        }
    }

    #endregion

    #region ステータス同期 & 再生制御

    private async Task RefreshStatusAndSongAsync()
    {
        if (!IsConnected) return;

        var status = await _mpd.GetStatusAsync();
        var song = await _mpd.GetCurrentSongAsync();

        _isSyncingFromServer = true;
        try
        {
            PlaybackState = status.State;
            IsPlaying = status.State == "play";
            Volume = status.Volume;
            IsRepeat = status.Repeat;
            IsRandom = status.Random;
            IsConsume = status.Consume;

            double rawDuration = status.Duration > 0 ? status.Duration : (song?.Duration ?? 0);
            DurationSeconds = rawDuration;

            _baseElapsedSeconds = status.Elapsed;
            ElapsedSeconds = status.Elapsed;
            if (IsPlaying)
                _syncStopwatch.Restart();
            else
                _syncStopwatch.Reset();
        }
        finally
        {
            _isSyncingFromServer = false;
        }

        if (song != null)
        {
            TrackTitle = song.DisplayTitle;
            TrackArtist = song.DisplayArtist;
            TrackAlbum = song.IsStream ? song.File : song.Album;
            await UpdateAlbumArtAsync(song.File);
        }
        else
        {
            TrackTitle = "No Track";
            TrackArtist = "-";
            TrackAlbum = "";
            await UpdateAlbumArtAsync(null);
        }
    }

    private async Task RefreshQueueAsync()
    {
        if (!IsConnected) return;
        var songs = await _mpd.GetPlaylistInfoAsync();
        Queue.Clear();
        foreach (var s in songs)
            Queue.Add(s);
    }

    private async Task UpdateAlbumArtAsync(string? songUri)
    {
        if (songUri == _lastSongUri) return;
        _lastSongUri = songUri;

        Bitmap? newBitmap = null;
        if (!string.IsNullOrEmpty(songUri))
        {
            var bytes = await _mpd.GetArtworkAsync(songUri);
            if (bytes != null)
            {
                using var ms = new MemoryStream(bytes);
                newBitmap = Bitmap.DecodeToWidth(ms, 400);
            }
        }

        var old = AlbumArt;
        AlbumArt = newBitmap;
        old?.Dispose();
    }

    [RelayCommand]
    private async Task TogglePlayPauseAsync()
    {
        await SendSafeCommandAsync(IsPlaying ? "pause 1" : "play");
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        await SendSafeCommandAsync("stop");
    }

    [RelayCommand]
    private async Task PreviousAsync()
    {
        if (!IsConnected) return;
        if (PlaybackState == "stop")
        {
            if (Queue.Count > 0)
                await SendSafeCommandAsync("play");
            return;
        }
        await SendSafeCommandAsync("previous");
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        if (!IsConnected) return;
        if (PlaybackState == "stop")
        {
            if (Queue.Count > 0)
                await SendSafeCommandAsync("play");
            return;
        }
        await SendSafeCommandAsync("next");
    }

    [RelayCommand]
    private async Task ShuffleQueueAsync()
    {
        if (!IsConnected || Queue.Count < 2) return;
        await SendSafeCommandAsync("shuffle");
        ConnectionStatus = "再生キューの曲順をシャッフルしました";
    }

    [RelayCommand]
    private async Task ClearQueueAsync()
    {
        await SendSafeCommandAsync("clear");
    }

    [RelayCommand]
    private async Task PlayTrackAsync(MpdSong? song)
    {
        if (!IsConnected || song == null) return;
        await SendSafeCommandAsync($"play {song.Pos}");
    }

    public async Task SeekToAsync(double seconds)
    {
        if (!IsConnected || PlaybackState == "stop" || DurationSeconds <= 0) return;
        _baseElapsedSeconds = seconds;
        if (IsPlaying)
            _syncStopwatch.Restart();
        await SendSafeCommandAsync($"seekcur {seconds.ToString("F1", CultureInfo.InvariantCulture)}");
    }

    public async ValueTask DisposeAsync()
    {
        _progressTimer.Stop();
        _syncStopwatch.Stop();
        AlbumArt?.Dispose();
        await _mpd.DisposeAsync();
    }

    #endregion
}
