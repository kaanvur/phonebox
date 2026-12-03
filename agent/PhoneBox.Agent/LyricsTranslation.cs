using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace PhoneBox.Agent;

/// <summary>Translates agent-supplied lyrics; timing and track metadata stay in PhoneBox.</summary>
public sealed partial class LyricsTranslation : IDisposable
{
    internal const int MaxChars = 12_000;
    private const int MaxLines = 250;
    private const string Endpoint = "https://translate.googleapis.com/translate_a/t";
    private readonly HttpClient _http;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 40 });
    private readonly SemaphoreSlim _outbound = new(1);

    public LyricsTranslation(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        }) { MaxResponseContentBufferSize = 256 * 1024 };
    }

    public static bool Supports(string language) => language is
        "ar" or "de" or "en" or "es" or "fr" or "hi" or "id" or "it" or "ja" or "ko" or "nl" or "pl"
        or "pt" or "ru" or "th" or "tr" or "uk" or "vi" or "zh-CN" or "zh-TW";

    /// <summary>Names the exact lyrics the panel displayed, so a late tap can't send another song's words.</summary>
    public static string? IdFor(LyricsResult lyrics, string language)
    {
        if (lyrics.Status != "ok" || lyrics.Instrumental
            || (string.IsNullOrWhiteSpace(lyrics.Synced) && string.IsNullOrWhiteSpace(lyrics.Plain))
            || (lyrics.Synced?.Length ?? 0) + (lyrics.Plain?.Length ?? 0) > MaxChars)
            return null;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { language, lyrics.Title, lyrics.Artist, lyrics.Synced, lyrics.Plain })));
    }

    public async Task<LyricsResult> TranslateAsync(LyricsResult lyrics, string? id, string language,
        Func<bool> isAllowed, CancellationToken ct)
    {
        if (!Supports(language) || id is null || IdFor(lyrics, language) != id) return new LyricsResult("error");
        if (!isAllowed()) return new LyricsResult("off");
        if (_cache.TryGetValue<LyricsResult>(id, out var cached) && cached is not null) return cached;
        // A paired panel can ask for many languages; keep only one outbound operation in flight.
        if (!await _outbound.WaitAsync(0, ct)) return new LyricsResult("error");
        try
        {
            var timed = (lyrics.Synced ?? "").Split('\n')
                .Select(row => TimedLine().Match(row.TrimEnd('\r'))).Where(match => match.Success)
                .Select(match => (Prefix: match.Groups[1].Value, Text: match.Groups[2].Value.Trim())).ToArray();
            var rows = timed.Length > 0 ? timed : (lyrics.Plain ?? "").Split('\n')
                .Select(row => (Prefix: "", Text: row.Trim())).ToArray();
            var distinct = rows.Select(row => row.Text).Where(text => text.Length > 0).Distinct().ToArray();
            if (distinct.Length == 0 || rows.Length > MaxLines) return new LyricsResult("error");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var words = new Dictionary<string, string>();
            foreach (var group in distinct.Chunk(40))
            {
                // An individual q for each line lets the provider translate repeated choruses once and return
                // one answer per line. Translating an LRC document as a paragraph can move or erase timestamps.
                using var form = new FormUrlEncodedContent(group.Select(text => new KeyValuePair<string, string>("q", text)));
                // shortcut: this is Google's public web endpoint; switch to a documented provider if its format changes.
                if (!isAllowed()) return new LyricsResult("off");
                using var response = await _http.PostAsync($"{Endpoint}?client=dict-chrome-ex&sl=auto&tl={language}", form, timeout.Token);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                var answers = doc.RootElement;
                if (answers.ValueKind != JsonValueKind.Array || answers.GetArrayLength() != group.Length)
                    return new LyricsResult("error");
                for (var i = 0; i < group.Length; i++)
                {
                    var answer = answers[i];
                    if (answer.ValueKind != JsonValueKind.Array || answer.GetArrayLength() == 0
                        || answer[0].ValueKind != JsonValueKind.String || answer[0].GetString() is not { } text
                        || string.IsNullOrWhiteSpace(text) || text.IndexOfAny(['\r', '\n']) >= 0)
                        return new LyricsResult("error");
                    words.Add(group[i], text.Trim());
                }
            }
            if (!isAllowed()) return new LyricsResult("off");
            var output = string.Join('\n', rows.Select(row => row.Prefix + words.GetValueOrDefault(row.Text, row.Text)));
            var result = timed.Length > 0 ? new LyricsResult("ok", Synced: output) : new LyricsResult("ok", Plain: output);
            _cache.Set(id, result, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(1)));
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return new LyricsResult("error");
        }
        finally { _outbound.Release(); }
    }

    [GeneratedRegex(@"^(\s*(?:\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\]\s*)+)(.*)$")]
    private static partial Regex TimedLine();

    public void Dispose()
    {
        _http.Dispose();
        _cache.Dispose();
        _outbound.Dispose();
    }
}
