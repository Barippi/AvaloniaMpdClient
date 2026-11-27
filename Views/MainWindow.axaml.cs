using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AvaloniaMpdClient.Models;
using AvaloniaMpdClient.ViewModels;

namespace AvaloniaMpdClient.Views;

public partial class MainWindow : Window
{
    private const string DragFormatLibraryNode = "AvaloniaMpdClient.LibraryNode";
    private Point? _dragStartPoint;
    private LibraryNode? _dragCandidateNode;
    private bool _isDragging;

    public MainWindow()
    {
        InitializeComponent();

        QueueDropZone.AddHandler(DragDrop.DragOverEvent, QueueDropZone_DragOver);
        QueueDropZone.AddHandler(DragDrop.DragLeaveEvent, QueueDropZone_DragLeave);
        QueueDropZone.AddHandler(DragDrop.DropEvent, QueueDropZone_Drop);

        StoredPlaylistDropZone.AddHandler(DragDrop.DragOverEvent, StoredPlaylistDropZone_DragOver);
        StoredPlaylistDropZone.AddHandler(DragDrop.DragLeaveEvent, StoredPlaylistDropZone_DragLeave);
        StoredPlaylistDropZone.AddHandler(DragDrop.DropEvent, StoredPlaylistDropZone_Drop);
    }

    private async void SeekSlider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && sender is Slider slider)
        {
            await vm.SeekToAsync(slider.Value);
        }
    }

    private async void QueueList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && sender is ListBox listBox && listBox.SelectedItem is MpdSong song)
        {
            await vm.PlayTrackCommand.ExecuteAsync(song);
        }
    }

    private async void ImportM3uToServerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "MPDサーバーへ直接登録する M3U / M3U8 ファイルを選択",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("M3U Playlist") { Patterns = new[] { "*.m3u", "*.m3u8" } },
                FilePickerFileTypes.All
            }
        });

        var file = files.FirstOrDefault();
        if (file?.TryGetLocalPath() is { } localPath)
        {
            await vm.ImportLocalM3uToStoredPlaylistAsync(localPath);
        }
    }

    private async void ImportM3uButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "M3U / M3U8 プレイリストをキューへ追加",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("M3U Playlist") { Patterns = new[] { "*.m3u", "*.m3u8" } },
                FilePickerFileTypes.All
            }
        });

        var file = files.FirstOrDefault();
        if (file?.TryGetLocalPath() is { } localPath)
        {
            await vm.ImportLocalM3uFileAsync(localPath, replaceAndPlay: false);
        }
    }

    private async void ExportM3uButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "M3U8 プレイリストとして保存",
            DefaultExtension = "m3u8",
            SuggestedFileName = "playlist.m3u8",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("M3U8 Playlist (UTF-8)") { Patterns = new[] { "*.m3u8", "*.m3u" } }
            }
        });

        if (file?.TryGetLocalPath() is { } localPath)
        {
            vm.ExportQueueToLocalM3uFile(localPath);
        }
    }

    private void LibraryNode_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.Source is Visual visual && visual.FindAncestorOfType<Button>() != null)
            return;

        if (sender is Control { DataContext: LibraryNode { IsPlaceholder: false } node })
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidateNode = node;
            _isDragging = false;
        }
    }

    private async void LibraryNode_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStartPoint == null || _dragCandidateNode == null || _isDragging)
            return;

        var currentPos = e.GetPosition(this);
        var diff = currentPos - _dragStartPoint.Value;

        if (Math.Abs(diff.X) < 6 && Math.Abs(diff.Y) < 6)
            return;

        _isDragging = true;
        var node = _dragCandidateNode;
        _dragStartPoint = null;
        _dragCandidateNode = null;

#pragma warning disable CS0618
        var data = new DataObject();
        data.Set(DragFormatLibraryNode, node);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
#pragma warning restore CS0618

        _isDragging = false;
    }

    private void LibraryNode_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragStartPoint = null;
        _dragCandidateNode = null;
        _isDragging = false;
    }

    private void StoredPlaylistDropZone_DragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        bool canAccept = e.Data.Contains(DataFormats.Files);
#pragma warning restore CS0618

        if (canAccept)
        {
            e.DragEffects = DragDropEffects.Copy;
            StoredPlaylistDropZone.BorderBrush = Brushes.DodgerBlue;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void StoredPlaylistDropZone_DragLeave(object? sender, DragEventArgs e)
    {
        StoredPlaylistDropZone.BorderBrush = Brushes.Transparent;
    }

    private async void StoredPlaylistDropZone_Drop(object? sender, DragEventArgs e)
    {
        StoredPlaylistDropZone.BorderBrush = Brushes.Transparent;

        if (DataContext is not MainWindowViewModel vm)
            return;

#pragma warning disable CS0618
        if (e.Data.GetFiles() is { } droppedFiles)
        {
            foreach (var item in droppedFiles)
            {
                if (item.TryGetLocalPath() is { } path)
                {
                    string ext = Path.GetExtension(path);
                    if (ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        await vm.ImportLocalM3uToStoredPlaylistAsync(path);
                    }
                }
            }
            e.Handled = true;
        }
#pragma warning restore CS0618
    }

    private void QueueDropZone_DragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        bool canAccept = e.Data.Contains(DragFormatLibraryNode) || e.Data.Contains(DataFormats.Files);
#pragma warning restore CS0618

        if (canAccept)
        {
            e.DragEffects = DragDropEffects.Copy;
            QueueDropZone.BorderBrush = Brushes.DodgerBlue;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void QueueDropZone_DragLeave(object? sender, DragEventArgs e)
    {
        QueueDropZone.BorderBrush = Brushes.Transparent;
    }

    private async void QueueDropZone_Drop(object? sender, DragEventArgs e)
    {
        QueueDropZone.BorderBrush = Brushes.Transparent;

        if (DataContext is not MainWindowViewModel vm)
            return;

#pragma warning disable CS0618
        if (e.Data.Get(DragFormatLibraryNode) is LibraryNode node)
        {
            await vm.EnqueueNodeAsync(node, replaceAndPlay: false);
            e.Handled = true;
            return;
        }

        if (e.Data.GetFiles() is { } droppedFiles)
        {
            foreach (var item in droppedFiles)
            {
                if (item.TryGetLocalPath() is { } path)
                {
                    string ext = Path.GetExtension(path);
                    if (ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        await vm.ImportLocalM3uFileAsync(path, replaceAndPlay: false);
                    }
                }
            }
            e.Handled = true;
        }
#pragma warning restore CS0618
    }
}
