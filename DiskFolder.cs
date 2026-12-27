using System.Collections.Concurrent;

// Виртуальная папка меняет только собственные клавиши DeckPulse.
// Отдельное состояние на устройство: два контроллера не влияют друг на друга.
record KeyBinding(string Action, string Device);
enum FolderRouteKind { Blank, Summary, Back, Disk }
record struct FolderRoute(FolderRouteKind Kind, char Letter = '\0');

sealed class DiskFolder
{
    internal const string Prefix = "com.rkfsociety.deckpulse.folder.";
    internal const string ToggleAction = Prefix + "toggle";
    internal const string Letters = "CEFGH";
    private readonly ConcurrentDictionary<string, bool> open = new(StringComparer.Ordinal);

    internal static char? SlotLetter(string action)
    {
        const string slot = Prefix + "slot.";
        return action.StartsWith(slot, StringComparison.Ordinal) &&
               action.Length == slot.Length + 1 &&
               Letters.Contains(char.ToUpperInvariant(action[^1])) ? char.ToUpperInvariant(action[^1]) : null;
    }
    internal static bool IsAction(string action) => action == ToggleAction || SlotLetter(action) is not null;
    internal void Toggle(string device) => open.AddOrUpdate(device, true, (_, value) => !value);
    internal void Reset(string device) => open.TryRemove(device, out _);
    internal FolderRoute Resolve(string device, string action)
    {
        var expanded = open.TryGetValue(device, out var value) && value;
        if (action == ToggleAction) return new(expanded ? FolderRouteKind.Back : FolderRouteKind.Summary);
        if (expanded && SlotLetter(action) is char letter) return new(FolderRouteKind.Disk, letter);
        return new(FolderRouteKind.Blank);
    }

    // Взвешиваем по объёму, а не по среднему проценту; недоступные тома исключаем.
    internal static MetricCard Summary(IEnumerable<DiskSnapshot> snapshots, int? expectedCount=null)
    {
        var ready = snapshots.Where(x => x.Available && x.Total > 0)
            .GroupBy(x => x.Letter).Select(g => g.First()).ToArray();
        if (ready.Length == 0) return new("ДИСКИ", null, "OFFLINE", Style: CardStyle.Folder);
        decimal total = ready.Sum(x => (decimal)x.Total);
        decimal free = ready.Sum(x => (decimal)Math.Clamp(x.Free, 0, x.Total));
        int used = (int)Math.Clamp(Math.Round((1 - free / total) * 100), 0, 100);
        var gb = free / 1073741824m;
        string capacity = gb >= 1024 ? $"{gb / 1024:0.##} TB" : $"{gb:0.#} GB";
        int count=expectedCount ?? Letters.Length;
        string detail = ready.Length == count ? $"{capacity} FREE" : $"{ready.Length}/{count} · {capacity}";
        int alert = ready.Any(x => x.Used >= 90) ? 2 : ready.Any(x => x.Used >= 80) ? 1 : 0;
        return new("ДИСКИ", used, detail, Style: CardStyle.Folder, AlertLevel: alert);
    }
}
