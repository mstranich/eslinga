using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Media;
using Eslinga.Core.Docker;

namespace Eslinga.Gui.UI.Workbench;

public sealed record LogLineItem(
    int LineNumber,
    string TimestampText,
    string StreamTag,
    string Text,
    bool IsStderr,
    bool IsAlternate)
{
    private static readonly IBrush ZebraBrush = new SolidColorBrush(Color.FromArgb(16, 136, 136, 136));
    private static readonly IBrush StderrBrush = new SolidColorBrush(Color.Parse("#EF4444"));
    private static readonly IBrush StdoutTagBrush = new SolidColorBrush(Color.Parse("#64748B"));

    public IBrush RowBackground => IsAlternate ? ZebraBrush : Brushes.Transparent;
    public IBrush StreamForeground => IsStderr ? StderrBrush : StdoutTagBrush;
}

/// <summary>
/// Observable collection supporting single-notification batch inserts to keep virtualized UI updates fast.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return;
        }

        CheckReentrancy();
        foreach (T item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// Bounded log buffer with batched/incremental substring and exact filtering for virtualized log rendering.
/// </summary>
public sealed class LogBufferAndFilter : INotifyPropertyChanged
{
    private readonly record struct RawLogEntry(
        int LineNumber,
        string TimestampText,
        string StreamTag,
        string Text,
        bool IsStderr);

    private readonly List<RawLogEntry> _rawEntries = [];
    private string _filterText = string.Empty;
    private bool _exactMatch;
    private int _nextLineNumber = 1;

    public event PropertyChangedEventHandler? PropertyChanged;

    public LogBufferAndFilter(int maxLines = 20_000)
    {
        if (maxLines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLines));
        }

        MaxLines = maxLines;
    }

    public int MaxLines { get; }

    public BulkObservableCollection<LogLineItem> FilteredLines { get; } = [];

    public int TotalCount => _rawEntries.Count;
    public int FilteredCount => FilteredLines.Count;
    public bool IsEmpty => FilteredLines.Count == 0;

    public string FilterText
    {
        get => _filterText;
        set
        {
            string normalized = value ?? string.Empty;
            if (string.Equals(_filterText, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _filterText = normalized;
            OnPropertyChanged();
            RebuildFilter();
        }
    }

    public bool ExactMatch
    {
        get => _exactMatch;
        set
        {
            if (_exactMatch == value)
            {
                return;
            }

            _exactMatch = value;
            OnPropertyChanged();
            RebuildFilter();
        }
    }

    public void Append(DockerLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        AppendRange([entry]);
    }

    public void AppendRange(IReadOnlyList<DockerLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        List<LogLineItem> matching = new(entries.Count);
        int baseIndex = FilteredLines.Count;

        foreach (DockerLogEntry entry in entries)
        {
            if (entry is null)
            {
                continue;
            }

            RawLogEntry raw = ToRaw(entry);
            _rawEntries.Add(raw);

            if (Matches(raw))
            {
                matching.Add(ToLineItem(raw, baseIndex + matching.Count));
            }
        }

        if (_rawEntries.Count > MaxLines + 1000)
        {
            int overflow = _rawEntries.Count - MaxLines;
            _rawEntries.RemoveRange(0, overflow);
            RebuildFilter();
            OnPropertyChanged(nameof(TotalCount));
            return;
        }

        if (matching.Count == 1)
        {
            FilteredLines.Add(matching[0]);
            OnPropertyChanged(nameof(FilteredCount));
            OnPropertyChanged(nameof(IsEmpty));
        }
        else if (matching.Count > 1)
        {
            FilteredLines.AddRange(matching);
            OnPropertyChanged(nameof(FilteredCount));
            OnPropertyChanged(nameof(IsEmpty));
        }

        OnPropertyChanged(nameof(TotalCount));
    }

    public void Clear()
    {
        _rawEntries.Clear();
        FilteredLines.Clear();
        _nextLineNumber = 1;
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void RebuildFilter()
    {
        FilteredLines.Clear();
        if (_rawEntries.Count > 0)
        {
            List<LogLineItem> matching = [];
            int idx = 0;
            foreach (RawLogEntry raw in _rawEntries)
            {
                if (Matches(raw))
                {
                    matching.Add(ToLineItem(raw, idx++));
                }
            }

            if (matching.Count > 0)
            {
                FilteredLines.AddRange(matching);
            }
        }

        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public string ExportFilteredText()
    {
        if (FilteredLines.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        foreach (LogLineItem item in FilteredLines)
        {
            if (!string.IsNullOrEmpty(item.TimestampText))
            {
                sb.Append(item.TimestampText).Append(' ');
            }

            sb.Append('[').Append(item.StreamTag).Append("] ").AppendLine(item.Text);
        }

        return sb.ToString().TrimEnd();
    }

    private RawLogEntry ToRaw(DockerLogEntry entry)
    {
        string timestamp = entry.Timestamp.HasValue
            ? entry.Timestamp.Value.ToLocalTime().ToString("HH:mm:ss")
            : string.Empty;
        bool isStderr = entry.Stream == DockerLogStreamType.Stderr;
        string streamTag = isStderr ? "ERR" : "OUT";
        return new RawLogEntry(_nextLineNumber++, timestamp, streamTag, entry.Text, isStderr);
    }

    private bool Matches(RawLogEntry raw)
    {
        if (string.IsNullOrEmpty(_filterText))
        {
            return true;
        }

        StringComparison comparison = _exactMatch
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        return raw.Text.Contains(_filterText, comparison);
    }

    private static LogLineItem ToLineItem(RawLogEntry raw, int visibleIndex)
    {
        return new LogLineItem(
            raw.LineNumber,
            raw.TimestampText,
            raw.StreamTag,
            raw.Text,
            raw.IsStderr,
            IsAlternate: (visibleIndex & 1) == 1);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
