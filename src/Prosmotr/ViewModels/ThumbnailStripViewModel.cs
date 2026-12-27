using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Prosmotr.Models;
using Prosmotr.Services.Abstractions;

namespace Prosmotr.ViewModels;

/// <summary>Лента миниатюр текущей папки; выбор миниатюры = переход к файлу.</summary>
public sealed partial class ThumbnailStripViewModel : ViewModelBase, IDisposable
{
    private const int ThumbSize = 128;
    private const int AddBatchSize = 100;

    private readonly IThumbnailService _thumbs;
    private readonly ConcurrentQueue<(ThumbnailEntry Entry, ImageSource Image)> _thumbQueue = new();
    // Уже запрошенные миниатюры: EnsureThumbnail зовётся из view на каждый
    // показ контейнера и на каждый скролл.
    private readonly HashSet<ThumbnailEntry> _requestedThumbs = new();
    private CancellationTokenSource? _cts;
    private bool _suppressSelection;

    public ObservableCollection<ThumbnailEntry> Items { get; } = new();

    [ObservableProperty] private ThumbnailEntry? _selected;

    /// <summary>Пользователь выбрал миниатюру (нужно перейти к файлу).</summary>
    public event EventHandler<MediaItem>? SelectionRequested;

    public ThumbnailStripViewModel(IThumbnailService thumbs) => _thumbs = thumbs;

    partial void OnSelectedChanged(ThumbnailEntry? value)
    {
        if (value != null && !_suppressSelection)
            SelectionRequested?.Invoke(this, value.Item);
    }

    public async Task SetItemsAsync(IReadOnlyList<MediaItem> items, MediaItem? current = null)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // Снимок уже декодированных миниатюр по пути. При rebuild (удаление/восстановление/
        // пересортировка — NavigationService поднимает ListChanged на каждую мутацию)
        // переиспользуем готовые ImageSource, чтобы не декодировать заново всю папку
        // (особенно дорого для WEBP/HEIC через Magick) и чтобы лента не мигала.
        var prevThumbs = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Items)
            if (e.Thumbnail != null)
                prevThumbs[e.Item.FullPath] = e.Thumbnail;

        Items.Clear();
        _requestedThumbs.Clear();

        var entries = items.Select(it =>
        {
            var entry = new ThumbnailEntry(it);
            if (prevThumbs.TryGetValue(it.FullPath, out var img))
                entry.Thumbnail = img; // переиспользуем готовую миниатюру
            return entry;
        }).ToList();

        // Добавляем порциями, чтобы UI-поток не блокировался на минуты
        for (int i = 0; i < entries.Count; i += AddBatchSize)
        {
            if (ct.IsCancellationRequested) return;

            int count = Math.Min(AddBatchSize, entries.Count - i);
            for (int j = 0; j < count; j++)
                Items.Add(entries[i + j]);

            // Даём WPF отрисовать кадр между пачками
            if (i + AddBatchSize < entries.Count)
                await Dispatcher.Yield(DispatcherPriority.Render);
        }

        _ = LoadThumbnailsAsync(entries, current, ct);
    }

    /// <summary>Подсветить миниатюру текущего файла без срабатывания навигации.</summary>
    public void SetCurrent(MediaItem? item)
    {
        _suppressSelection = true;
        try
        {
            foreach (var e in Items) e.IsSelected = false;

            var match = item == null
                ? null
                : Items.FirstOrDefault(e =>
                    string.Equals(e.Item.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));

            if (match != null) match.IsSelected = true;
            Selected = match;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private async Task LoadThumbnailsAsync(List<ThumbnailEntry> entries, MediaItem? priority, CancellationToken ct)
    {
        // Декодируем только миниатюру текущего файла. Остальные грузятся по мере
        // показа контейнеров ленты (EnsureThumbnail зовётся из view): раньше тут
        // параллельно декодировалась вся папка, даже если лента свёрнута.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || priority == null) return;

        var priorityEntry = entries.FirstOrDefault(e =>
            string.Equals(e.Item.FullPath, priority.FullPath, StringComparison.OrdinalIgnoreCase));
        if (priorityEntry == null || priorityEntry.Thumbnail != null) return;

        try
        {
            var img = await _thumbs.GetThumbnailAsync(priorityEntry.Item, ThumbSize, ct).ConfigureAwait(false);
            if (img == null || ct.IsCancellationRequested) return;
            _thumbQueue.Enqueue((priorityEntry, img));
            await dispatcher.InvokeAsync(FlushThumbnailQueue);
        }
        catch (OperationCanceledException) { }
        catch { /* игнорируем */ }
    }

    /// <summary>
    /// Загрузка миниатюры для элемента, который сейчас показан в ленте.
    /// View зовёт это при появлении контейнера и при скролле.
    /// </summary>
    public void EnsureThumbnail(ThumbnailEntry entry)
    {
        if (entry.Thumbnail != null || !_requestedThumbs.Add(entry)) return;
        _ = LoadOneAsync(entry, _cts?.Token ?? CancellationToken.None);
    }

    private async Task LoadOneAsync(ThumbnailEntry entry, CancellationToken ct)
    {
        try
        {
            var img = await _thumbs.GetThumbnailAsync(entry.Item, ThumbSize, ct).ConfigureAwait(false);
            if (img == null || ct.IsCancellationRequested) return;
            _thumbQueue.Enqueue((entry, img));
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null)
                await dispatcher.InvokeAsync(FlushThumbnailQueue);
        }
        catch (OperationCanceledException) { }
        catch { /* игнорируем ошибки отдельных миниатюр */ }
    }

    private void FlushThumbnailQueue()
    {
        while (_thumbQueue.TryDequeue(out var pair))
        {
            if (pair.Entry.Thumbnail == null)
                pair.Entry.Thumbnail = pair.Image;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
