using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Program
{
    private const int PollIntervalMs = 2000;
    private const string CachePath = "key_cache.json";

    private static async Task Main()
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var cache = TrackKeyCache.Load(CachePath);
        string? apiKey = Environment.GetEnvironmentVariable("GETSONGBPM_API_KEY");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        var lookup = new KeyLookupService(http, apiKey);

        Console.WriteLine($"GetSongBPM key configured: {(string.IsNullOrWhiteSpace(apiKey) ? "NO (set GETSONGBPM_API_KEY)" : "YES")}");
        Console.WriteLine("Watching Spotify process... Type 'track Artist - Title' to test manually, or Ctrl+C to exit.");

        // Optional smoke test so you can immediately verify API wiring vs. Spotify metadata
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            var probe = await lookup.LookupAsync("Metallica", "Enter Sandman", cts.Token);
            Console.WriteLine($"[probe] Metallica - Enter Sandman -> {probe.Key ?? "null"} ({probe.Reason})");
        }

        string? lastRawTitle = null;
        string? manualOverride = null;

        // Background stdin reader for manual track tests (bypasses Spotify window-title quirks)
        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                string? line = await Console.In.ReadLineAsync(cts.Token);
                if (line is null) break;

                string trimmed = line.Trim();
                if (trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    manualOverride = null;
                    lastRawTitle = null;
                    Console.WriteLine("[manual override cleared]");
                }
                else if (trimmed.StartsWith("track ", StringComparison.OrdinalIgnoreCase))
                {
                    manualOverride = trimmed["track ".Length..].Trim();
                    lastRawTitle = null;
                }
            }
        }, cts.Token);

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                string? rawTitle = manualOverride ?? SpotifyProcessReader.TryGetActiveWindowTitle();

                if (string.IsNullOrWhiteSpace(rawTitle))
                {
                    if (lastRawTitle is not null)
                    {
                        Console.WriteLine("[spotify idle / paused]");
                        lastRawTitle = null;
                    }
                    await Task.Delay(PollIntervalMs, cts.Token);
                    continue;
                }

                if (string.Equals(rawTitle, lastRawTitle, StringComparison.Ordinal))
                {
                    await Task.Delay(PollIntervalMs, cts.Token);
                    continue;
                }

                lastRawTitle = rawTitle;

                if (!SpotifyTitleParser.TryParse(rawTitle, out string artist, out string title))
                {
                    Console.WriteLine($"[spotify] raw=\"{rawTitle}\" -> could not split artist/title");
                    await Task.Delay(PollIntervalMs, cts.Token);
                    continue;
                }

                string displayLabel = $"{artist} - {title}";
                if (cache.TryGet(displayLabel, out string cachedKey))
                {
                    Console.WriteLine($"[cache] {displayLabel} -> {cachedKey}");
                    await Task.Delay(PollIntervalMs, cts.Token);
                    continue;
                }

                var (rawKey, reason) = await lookup.LookupAsync(artist, title, cts.Token);
                string? normalizedKey = KeyNormalizer.Normalize(rawKey);

                if (normalizedKey is not null)
                {
                    Console.WriteLine($"[now playing] {displayLabel} -> {normalizedKey} ({reason})");
                    cache.Set(displayLabel, normalizedKey);
                    cache.Save(CachePath);
                }
                else
                {
                    string detail = rawKey is not null ? $"unparsed_key_of=\"{rawKey}\"" : reason;
                    Console.WriteLine($"[now playing] {displayLabel} -> Unknown ({detail})");
                }

                await Task.Delay(PollIntervalMs, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("\nStopping...");
        }
    }
}

static class SpotifyProcessReader
{
    public static string? TryGetActiveWindowTitle()
    {
        foreach (var proc in Process.GetProcessesByName("Spotify"))
        {
            using (proc)
            {
                string title = proc.MainWindowTitle;
                if (string.IsNullOrWhiteSpace(title)) continue;
                if (title.Equals("Spotify", StringComparison.OrdinalIgnoreCase)) continue;
                if (title.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase)) continue;
                if (title.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase)) continue;
                if (title.Equals("Advertisement", StringComparison.OrdinalIgnoreCase)) continue;
                return title.Trim();
            }
        }
        return null;
    }
}

static class SpotifyTitleParser
{
    public static bool TryParse(string rawTitle, out string artist, out string title)
    {
        artist = "";
        title = "";

        string cleaned = rawTitle.Trim();
        foreach (string suffix in new[] { " - Spotify", " – Spotify", " — Spotify" })
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^suffix.Length].Trim();
                break;
            }
        }

        string[] separators = { " - ", " – ", " — " };
        foreach (string sep in separators)
        {
            int idx = cleaned.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0 && idx + sep.Length < cleaned.Length)
            {
                artist = cleaned[..idx].Trim();
                title = cleaned[(idx + sep.Length)..].Trim();
                return true;
            }
        }

        return false;
    }
}

static class TrackQueryCleaner
{
    public static (string Artist, string Title) CleanForSearch(string artist, string title)
    {
        string cleanArtist = artist.Split(',', '&')[0].Trim();
        string cleanTitle = Regex.Replace(title, @"(\(|\[).*?(\)|\])", "").Trim();
        cleanTitle = Regex.Replace(
            cleanTitle,
            @"\s*-\s*(remastered|live|edit|mix|version).*$",
            "",
            RegexOptions.IgnoreCase).Trim();

        return (
            string.IsNullOrWhiteSpace(cleanArtist) ? artist.Trim() : cleanArtist,
            string.IsNullOrWhiteSpace(cleanTitle) ? title.Trim() : cleanTitle
        );
    }
}

sealed class KeyLookupService
{
    private readonly HttpClient _http;
    private readonly string? _apiKey;

    public KeyLookupService(HttpClient http, string? getSongBpmApiKey)
    {
        _http = http;
        _apiKey = string.IsNullOrWhiteSpace(getSongBpmApiKey) ? null : getSongBpmApiKey.Trim();
    }

    public async Task<(string? Key, string Reason)> LookupAsync(string artist, string title, CancellationToken ct)
    {
        if (_apiKey is null)
            return (null, "no_api_key");

        var (cleanArtist, cleanTitle) = TrackQueryCleaner.CleanForSearch(artist, title);

        try
        {
            string? key = await TryGetSongBpmAsync($"song:{cleanTitle} artist:{cleanArtist}", ct);
            if (key is not null) return (key, "getsongbpm:strict");

            key = await TryGetSongBpmAsync($"{cleanTitle} {cleanArtist}", ct);
            if (key is not null) return (key, "getsongbpm:broad");

            return (null, "empty_search_or_missing_key_of");
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex)
        {
            return (null, $"http_error:{ex.Message}");
        }
        catch (Exception ex)
        {
            return (null, $"lookup_error:{ex.Message}");
        }
    }

    private async Task<string?> TryGetSongBpmAsync(string lookupQuery, CancellationToken ct)
    {
        string url =
            $"https://api.getsongbpm.com/search/?api_key={Uri.EscapeDataString(_apiKey!)}&type=both&lookup={Uri.EscapeDataString(lookupQuery)}";

        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
        if (doc is null || !doc.RootElement.TryGetProperty("search", out var results) || results.GetArrayLength() == 0)
            return null;

        foreach (var item in results.EnumerateArray())
        {
            if (item.TryGetProperty("key_of", out var keyProp))
            {
                string? raw = keyProp.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                    return raw.Trim();
            }
        }

        return null;
    }
}

static class KeyNormalizer
{
    private static readonly Dictionary<string, string> RootMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C"] = "C", ["B#"] = "C",
        ["C#"] = "C#", ["Db"] = "C#",
        ["D"] = "D",
        ["D#"] = "D#", ["Eb"] = "D#",
        ["E"] = "E", ["Fb"] = "E",
        ["F"] = "F", ["E#"] = "F",
        ["F#"] = "F#", ["Gb"] = "F#",
        ["G"] = "G",
        ["G#"] = "G#", ["Ab"] = "G#",
        ["A"] = "A",
        ["A#"] = "A#", ["Bb"] = "A#",
        ["B"] = "B", ["Cb"] = "B"
    };

    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();

        bool minor = false;
        if (s.EndsWith(" minor", StringComparison.OrdinalIgnoreCase)) { minor = true; s = s[..^6].Trim(); }
        else if (s.EndsWith(" major", StringComparison.OrdinalIgnoreCase)) { s = s[..^6].Trim(); }
        else if (s.EndsWith("m", StringComparison.Ordinal) && !s.EndsWith("dim", StringComparison.OrdinalIgnoreCase))
        {
            minor = true;
            s = s[..^1].Trim();
        }

        return RootMap.TryGetValue(s, out string? root)
            ? $"{root} {(minor ? "minor" : "major")}"
            : null;
    }
}

sealed class TrackKeyCache
{
    private Dictionary<string, string> _entries = new(StringComparer.OrdinalIgnoreCase);

    public static TrackKeyCache Load(string path)
    {
        var cache = new TrackKeyCache();
        if (!File.Exists(path)) return cache;
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (data is not null)
                cache._entries = new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch { }
        return cache;
    }

    public bool TryGet(string track, out string key) => _entries.TryGetValue(track, out key!);
    public void Set(string track, string key) => _entries[track] = key;
    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true }));
}
