using System.Globalization;
using System.Text.Json;

internal enum LimitProvider { Codex, Gemini, Claude }

// Снимок двух окон одного провайдера. Отсутствие значения не равно нулевому остатку.
internal sealed record ProviderLimitSnapshot(decimal? FiveHour, decimal? Weekly)
{
    internal static readonly ProviderLimitSnapshot Unavailable = new(null, null);
}

// Единый локальный снимок лимитов LIMORA для Codex, Gemini и Claude / GPT.
// Сохраняет совместимость со старым форматом LIMORA (только верхнеуровневый Codex)
// и со старыми отдельными UUID-действиями Codex.
internal sealed record LimoraLimitsSnapshot(
    ProviderLimitSnapshot Codex,
    ProviderLimitSnapshot Gemini,
    ProviderLimitSnapshot Claude)
{
    internal const string LegacyPrefix = "com.rkfsociety.deckpulse.codex.";
    internal const string FiveHourAction = LegacyPrefix + "five_hour";
    internal const string WeeklyAction = LegacyPrefix + "weekly";

    internal const string ProviderPrefix = "com.rkfsociety.deckpulse.limits.";
    internal const string CodexAction = ProviderPrefix + "codex";
    internal const string GeminiAction = ProviderPrefix + "gemini";
    internal const string ClaudeAction = ProviderPrefix + "claude";

    internal const int MaxBytes = 8192;
    internal static readonly LimoraLimitsSnapshot Unavailable = new(
        ProviderLimitSnapshot.Unavailable,
        ProviderLimitSnapshot.Unavailable,
        ProviderLimitSnapshot.Unavailable);

    private static readonly string[] UtcFormats = {
        "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
    };

    internal static bool IsLegacyAction(string? action) => action is FiveHourAction or WeeklyAction;

    internal static bool TryGetProvider(string? action, out LimitProvider provider)
    {
        switch (action) {
            case CodexAction: provider = LimitProvider.Codex; return true;
            case GeminiAction: provider = LimitProvider.Gemini; return true;
            case ClaudeAction: provider = LimitProvider.Claude; return true;
            default: provider = default; return false;
        }
    }

    internal static bool IsAction(string? action) => IsLegacyAction(action) || TryGetProvider(action, out _);

    internal ProviderLimitSnapshot ForProvider(LimitProvider provider) => provider switch {
        LimitProvider.Codex => Codex,
        LimitProvider.Gemini => Gemini,
        LimitProvider.Claude => Claude,
        _ => ProviderLimitSnapshot.Unavailable
    };

    internal decimal? ForLegacyAction(string action) =>
        action == FiveHourAction ? Codex.FiveHour : action == WeeklyAction ? Codex.Weekly : null;

    internal static LimoraLimitsSnapshot Read()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return Unavailable;
        return ReadFile(Path.Combine(root, "LIMORA", "deck-status.v1.json"), DateTimeOffset.UtcNow);
    }

    // Читаем один ограниченный файл; разрешаем атомарную замену поставщиком.
    // Повреждённые или недоступные данные никогда не подменяем прошлым снимком.
    internal static LimoraLimitsSnapshot ReadFile(string path, DateTimeOffset now)
    {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxBytes) return Unavailable;
            var bytes = new byte[MaxBytes + 1];
            int length = 0;
            while (length < bytes.Length) {
                int count = stream.Read(bytes, length, bytes.Length - length);
                if (count == 0) break;
                length += count;
            }
            return length > MaxBytes ? Unavailable : Parse(bytes.AsMemory(0, length), now);
        } catch (IOException) { return Unavailable; }
          catch (UnauthorizedAccessException) { return Unavailable; }
    }

    internal static LimoraLimitsSnapshot Parse(ReadOnlyMemory<byte> bytes, DateTimeOffset now)
    {
        if (bytes.Length is <= 0 or > MaxBytes) return Unavailable;
        // UTF-8 BOM допустим у некоторых локальных средств записи JSON.
        if (bytes.Length >= 3 && bytes.Span[0] == 0xef && bytes.Span[1] == 0xbb && bytes.Span[2] == 0xbf)
            bytes = bytes[3..];
        try {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (!UniqueObject(root)
                || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var version) || version != 1)
                return Unavailable;

            if (root.TryGetProperty("providers", out var providers)) {
                if (!UniqueObject(providers)) return Unavailable;
                return new(
                    ReadProvider(providers, "codex", now),
                    ReadProvider(providers, "gemini", now),
                    ReadProvider(providers, "claude", now));
            }

            // Обратная совместимость со старыми версиями LIMORA без раздела providers.
            return new(ReadSection(root, now), ProviderLimitSnapshot.Unavailable, ProviderLimitSnapshot.Unavailable);
        } catch (JsonException) { return Unavailable; }
    }

    private static ProviderLimitSnapshot ReadProvider(JsonElement providers, string key, DateTimeOffset now) =>
        providers.TryGetProperty(key, out var section) ? ReadSection(section, now) : ProviderLimitSnapshot.Unavailable;

    private static ProviderLimitSnapshot ReadSection(JsonElement section, DateTimeOffset now)
    {
        if (!UniqueObject(section)
            || !section.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String
            || state.GetString() != "ready"
            || !section.TryGetProperty("observed_at_utc", out var observed) || observed.ValueKind != JsonValueKind.String
            || !TryUtc(observed.GetString(), out var timestamp))
            return ProviderLimitSnapshot.Unavailable;
        var age = now - timestamp;
        if (age < TimeSpan.FromSeconds(-30) || age > TimeSpan.FromMinutes(6))
            return ProviderLimitSnapshot.Unavailable;
        if (!section.TryGetProperty("windows", out var windows) || !UniqueObject(windows))
            return ProviderLimitSnapshot.Unavailable;
        return new(ReadWindow(windows, "five_hour"), ReadWindow(windows, "weekly"));
    }

    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static bool TryUtc(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrEmpty(value) || !(value.EndsWith("Z", StringComparison.Ordinal) || value.EndsWith("+00:00", StringComparison.Ordinal)))
            return false;
        return DateTimeOffset.TryParseExact(value, UtcFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out timestamp) && timestamp.Offset == TimeSpan.Zero;
    }

    private static decimal? ReadWindow(JsonElement windows, string key)
    {
        if (!windows.TryGetProperty(key, out var window) || !UniqueObject(window)
            || !window.TryGetProperty("remaining_percent", out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var raw) || !double.IsFinite(raw) || raw < 0 || raw > 100
            || !value.TryGetDecimal(out var remaining) || remaining < 0 || remaining > 100)
            return null;
        return remaining;
    }
}
