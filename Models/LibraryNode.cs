using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaMpdClient.Models;

/// <summary>
/// フォルダツリー表示用の遅延読み込みノード（ディレクトリ / 音楽ファイル / プレイリストファイル両対応）
/// </summary>
public partial class LibraryNode : ObservableObject
{
    private readonly Func<LibraryNode, Task>? _loadChildrenAsync;
    private readonly Func<LibraryNode, bool, Task>? _enqueueAsync;

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsPlaylist { get; }
    public bool IsPlaceholder { get; }
    public string SubText { get; }

    public string Icon => IsPlaceholder
        ? ""
        : (IsDirectory ? "📁" : (IsPlaylist ? "📜" : "🎵"));

    public ObservableCollection<LibraryNode> Children { get; } = new();

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isLoaded;

    public LibraryNode(
        string name,
        string fullPath,
        bool isDirectory,
        Func<LibraryNode, Task>? loadChildrenAsync = null,
        Func<LibraryNode, bool, Task>? enqueueAsync = null,
        string subText = "",
        bool isPlaceholder = false,
        bool isPlaylist = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsPlaylist = isPlaylist;
        _loadChildrenAsync = loadChildrenAsync;
        _enqueueAsync = enqueueAsync;
        SubText = subText;
        IsPlaceholder = isPlaceholder;

        if (IsDirectory && !IsPlaceholder)
        {
            Children.Add(new LibraryNode("読み込み中...", string.Empty, false, isPlaceholder: true));
        }
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && IsDirectory && !IsLoaded && _loadChildrenAsync != null)
        {
            _ = _loadChildrenAsync(this);
        }
    }

    [RelayCommand]
    private async Task AddToQueueAsync()
    {
        if (_enqueueAsync != null && !IsPlaceholder)
            await _enqueueAsync(this, false);
    }

    [RelayCommand]
    private async Task ReplaceAndPlayAsync()
    {
        if (_enqueueAsync != null && !IsPlaceholder)
            await _enqueueAsync(this, true);
    }
}
