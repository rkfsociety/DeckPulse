// Независимые кнопки: общая статистика всех локальных дисков и два самых заполненных по свободным байтам.
static class DiskOverview
{
    internal const string Prefix = "com.rkfsociety.deckpulse.disk.";
    internal const string SummaryAction = Prefix + "summary";
    internal const string FirstAction = Prefix + "lowfree.1";
    internal const string SecondAction = Prefix + "lowfree.2";

    internal static bool IsAction(string action) => action is SummaryAction or FirstAction or SecondAction;
    internal static int Rank(string action) => action == FirstAction ? 0 : action == SecondAction ? 1 : -1;
    internal static char[] FixedLetters()
    {
        try {
            return DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && char.IsAsciiLetter(x.Name[0]))
                .Select(x => char.ToUpperInvariant(x.Name[0])).Distinct().Order().ToArray();
        } catch (IOException) { return Array.Empty<char>(); }
          catch (UnauthorizedAccessException) { return Array.Empty<char>(); }
    }
    // Не сортируем по проценту: приоритет — реальный свободный объём; одинаковые значения стабильны.
    internal static DiskSnapshot[] LowestFree(IEnumerable<DiskSnapshot> snapshots) =>
        snapshots.Where(x=>x.Available && x.Total>0).GroupBy(x=>x.Letter).Select(g=>g.First())
            .OrderBy(x=>Math.Clamp(x.Free,0,x.Total)).ThenBy(x=>x.Letter).Take(2).ToArray();
}
