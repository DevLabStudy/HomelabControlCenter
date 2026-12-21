using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;

namespace HomelabControlCenter;

public sealed class EventLogService
{
    public ObservableCollection<AppEventEntry> Entries { get; } = new();

    public void Add(string level, string message)
    {
        Entries.Insert(0, new AppEventEntry
        {
            Timestamp = DateTime.Now,
            Level = level,
            Message = message
        });

        while (Entries.Count > 200)
            Entries.RemoveAt(Entries.Count - 1);
    }

    public string CopyText() =>
        string.Join(Environment.NewLine, Entries.Select(entry => entry.ToString()));
}

public sealed class AppEventEntry
{
    public DateTime Timestamp { get; init; }
    public string Level { get; init; } = "INFO";
    public string Message { get; init; } = string.Empty;

    public string TimeText => Timestamp.ToString("HH:mm:ss");
    public override string ToString() => $"[{Timestamp:yyyy-MM-dd HH:mm:ss}] {Level,-5} {Message}";
}
