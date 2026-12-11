using System.IO;
using System.Text.Json;
using MundoBrowser.Helpers;
using MundoBrowser.Interfaces;
using MundoBrowser.Models;

namespace MundoBrowser.Services;

public sealed class HistoryManager : IHistoryManager, IDisposable
{
    private const int MaxHistoryEntries = 25_000;
    private const long MaxHistoryFileBytes = 64 * 1024 * 1024;

    private readonly string _historyFilePath;
    private readonly string _historyBackupFilePath;
    private readonly List<HistoryEntry> _history;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly Lock _historyLock = new();
    private CancellationTokenSource? _saveDebounceCts;
    private int _isDirty;
    private bool _disposed;

    public HistoryManager() : this(null)
    {
    }

    internal HistoryManager(string? customHistoryFilePath)
    {
        if (string.IsNullOrWhiteSpace(customHistoryFilePath))
        {
            var appDataPath = AppRuntime.RoamingDataDirectory;
            Directory.CreateDirectory(appDataPath);
            _historyFilePath = Path.Combine(appDataPath, "history.json");
        }
        else
        {
            var dir = Path.GetDirectoryName(customHistoryFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _historyFilePath = customHistoryFilePath;
        }

        _historyBackupFilePath = _historyFilePath + ".bak";
        _history = LoadHistory();
    }

    private List<HistoryEntry> LoadHistory()
    {
        var history = TryLoadHistory(_historyFilePath) ?? TryLoadHistory(_historyBackupFilePath) ?? [];
        if (history.Count > MaxHistoryEntries)
            PruneToCapacity(history);
        return history;
    }

    private static List<HistoryEntry>? TryLoadHistory(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            using var stream = File.OpenRead(path);
            if (stream.Length == 0 || stream.Length > MaxHistoryFileBytes)
                return null;

            return JsonSerializer.Deserialize(stream, AppJsonContext.Default.ListHistoryEntry);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading history from {path}: {ex.Message}");
            return null;
        }
    }

    private void SaveHistory(bool immediate = false)
    {
        if (_disposed)
            return;

        Volatile.Write(ref _isDirty, 1);
        var cts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _saveDebounceCts, cts);
        TryCancel(previousCts);
        _ = SaveHistoryAsync(cts, immediate ? 0 : 250);
    }

    private async Task SaveHistoryAsync(CancellationTokenSource cts, int delayMs)
    {
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
            await PersistHistoryAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A newer save is already scheduled.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error saving history: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _saveDebounceCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task PersistHistoryAsync(CancellationToken cancellationToken)
    {
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<HistoryEntry> snapshot;
            lock (_historyLock)
            {
                snapshot = [.. _history];
            }

            if (File.Exists(_historyFilePath))
            {
                try
                {
                    var fi = new FileInfo(_historyFilePath);
                    if (fi.Length > 2)
                        File.Copy(_historyFilePath, _historyBackupFilePath, overwrite: true);
                }
                catch
                {
                    // Best-effort backup before atomic replace
                }
            }

            await AtomicFileHelper.WriteJsonAtomicAsync(_historyFilePath, snapshot, AppJsonContext.Default.ListHistoryEntry, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _isDirty, 0);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public async Task FlushAsync()
    {
        var pendingSave = Interlocked.Exchange(ref _saveDebounceCts, null);
        TryCancel(pendingSave);
        try
        {
            await PersistHistoryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error flushing history: {ex.Message}");
        }
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The scheduled save completed between the exchange and cancellation.
        }
    }

    private static bool IsTrackableUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("extension://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || url.Contains("internals.mundobrowser", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool UrlsEqual(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static void PruneToCapacity(List<HistoryEntry> entries)
    {
        if (entries.Count <= MaxHistoryEntries)
            return;

        // Keep the most valuable entries: frequent sites + recent visits
        var now = DateTime.Now;
        entries.Sort((a, b) => ComputeRetentionScore(b, now).CompareTo(ComputeRetentionScore(a, now)));
        entries.RemoveRange(MaxHistoryEntries, entries.Count - MaxHistoryEntries);
    }

    private static double ComputeRetentionScore(HistoryEntry entry, DateTime now)
    {
        double ageDays = Math.Max(0, (now - entry.VisitedAt).TotalDays);
        double recency = 100.0 / (1.0 + ageDays / 14.0);
        double frequency = Math.Log2(Math.Max(1, entry.VisitCount) + 1) * 40.0;
        return recency + frequency;
    }

    public void AddEntry(string url, string title = "")
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        url = url.Trim();
        if (!IsTrackableUrl(url))
            return;

        lock (_historyLock)
        {
            int existingIndex = -1;
            for (int i = 0; i < _history.Count; i++)
            {
                if (UrlsEqual(_history[i].Url, url))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                var existing = _history[existingIndex];
                existing.VisitCount++;
                existing.VisitedAt = DateTime.Now;
                if (!string.IsNullOrWhiteSpace(title))
                    existing.Title = title.Trim();

                // Move recently visited entry to the front so frequent/recent sites are never aged out
                if (existingIndex > 0)
                {
                    _history.RemoveAt(existingIndex);
                    _history.Insert(0, existing);
                }
            }
            else
            {
                _history.Insert(0, new HistoryEntry
                {
                    Url = url,
                    Title = string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim(),
                    VisitedAt = DateTime.Now,
                    VisitCount = 1
                });

                if (_history.Count > MaxHistoryEntries)
                    PruneToCapacity(_history);
            }
        }

        SaveHistory();
    }

    public void UpdateTitle(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
            return;

        url = url.Trim();
        title = title.Trim();
        if (!IsTrackableUrl(url))
            return;

        bool changed = false;
        lock (_historyLock)
        {
            for (int i = 0; i < _history.Count; i++)
            {
                if (UrlsEqual(_history[i].Url, url))
                {
                    if (!string.Equals(_history[i].Title, title, StringComparison.Ordinal))
                    {
                        _history[i].Title = title;
                        changed = true;
                    }
                    break;
                }
            }
        }

        if (changed)
            SaveHistory();
    }

    public bool RemoveEntry(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        url = url.Trim();
        int removedCount;
        lock (_historyLock)
        {
            removedCount = _history.RemoveAll(h => UrlsEqual(h.Url, url));
        }

        if (removedCount > 0)
        {
            SaveHistory(immediate: true);
            return true;
        }

        return false;
    }

    public List<HistoryEntry> SearchHistory(string query, int maxResults = 10)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        query = query.Trim();

        lock (_historyLock)
        {
            var matches = new List<HistoryEntry>();
            for (int i = 0; i < _history.Count; i++)
            {
                var entry = _history[i];
                if (entry.Url.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(entry.Title) && entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(entry);
                }
            }

            matches.Sort((a, b) =>
            {
                int cmp = b.VisitCount.CompareTo(a.VisitCount);
                return cmp != 0 ? cmp : b.VisitedAt.CompareTo(a.VisitedAt);
            });

            if (matches.Count <= maxResults)
                return matches;

            return matches.Take(maxResults).ToList();
        }
    }

    public void ClearHistory()
    {
        lock (_historyLock)
        {
            _history.Clear();
        }

        SaveHistory(immediate: true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (Volatile.Read(ref _isDirty) != 0)
        {
            try
            {
                FlushAsync().GetAwaiter().GetResult();
            }
            catch { }
        }

        _disposed = true;
        var pendingSave = Interlocked.Exchange(ref _saveDebounceCts, null);
        TryCancel(pendingSave);
        _saveLock.Dispose();
    }
}
