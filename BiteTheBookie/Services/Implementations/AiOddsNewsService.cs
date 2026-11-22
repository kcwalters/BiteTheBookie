using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BiteTheBookie.Data;
using BiteTheBookie.Models;
using BiteTheBookie.Services.Interfaces;
using BiteTheBookie.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;

namespace BiteTheBookie.Services.Implementations;

/// <summary>
/// Generates sports headlines with the Azure OpenAI (AI Foundry) <see cref="ChatClient"/>,
/// grounded on upcoming matchups and betting lines from The Odds API (<see cref="IOddsService"/>).
/// Generated stories are persisted to the database so a reader can open the full story from a
/// Details view. When the AI client is not configured or no odds are available, it degrades
/// gracefully by returning stories already stored (or an empty list).
/// </summary>
public class AiOddsNewsService : INewsService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly ChatClient? _chatClient;
    private readonly IOddsService _odds;
    private readonly ApplicationDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AiOddsNewsService> _logger;

    public AiOddsNewsService(
        IOddsService odds,
        ApplicationDbContext db,
        IMemoryCache cache,
        ILogger<AiOddsNewsService> logger,
        ChatClient? chatClient = null)
    {
        _odds = odds;
        _db = db;
        _cache = cache;
        _logger = logger;
        _chatClient = chatClient;
    }

    public async Task<IEnumerable<NewsItemViewModel>> GetLatestNewsAsync(int count = 5)
    {
        var max = Math.Max(1, count);
        var items = await GetForLeagueAsync(null);
        return items.Take(max);
    }

    public async Task<IEnumerable<NewsItemViewModel>> GetLatestNewsAsync(string feedUrl, int count)
    {
        var max = Math.Max(1, count);
        var league = ResolveLeague(feedUrl);
        var items = await GetForLeagueAsync(league);
        return items.Take(max);
    }

    public async Task<NewsItemViewModel> GetNewsByIdAsync(int id)
    {
        var story = await _db.NewsStories.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        return story is null ? new NewsItemViewModel() : ToViewModel(story);
    }

    private async Task<List<NewsItemViewModel>> GetForLeagueAsync(string? league)
    {
        var cacheKey = $"news:ai:{league ?? "all"}";

        if (_cache.TryGetValue(cacheKey, out List<NewsItemViewModel>? cached) && cached is { Count: > 0 })
            return cached;

        var items = await GenerateAndStoreAsync(league);

        // If generation produced nothing (AI/odds unavailable), fall back to the most recent
        // stories already saved in the database so the UI isn't blank.
        if (items.Count == 0)
            items = await LoadRecentAsync(league);

        if (items.Count > 0)
        {
            _cache.Set(cacheKey, items, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = CacheTtl
            });
        }

        return items;
    }

    private async Task<List<NewsItemViewModel>> LoadRecentAsync(string? league)
    {
        var query = _db.NewsStories.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(league))
            query = query.Where(s => s.League == league);

        var stories = await query
            .OrderByDescending(s => s.PublishedAt)
            .Take(20)
            .ToListAsync();

        return stories.Select(ToViewModel).ToList();
    }

    private async Task<List<NewsItemViewModel>> GenerateAndStoreAsync(string? league)
    {
        if (_chatClient is null)
        {
            _logger.LogWarning("AiOddsNewsService: Azure OpenAI ChatClient is not configured. Returning stored headlines only.");
            return new List<NewsItemViewModel>();
        }

        var matchups = await BuildMatchupSummaryAsync(league);
        if (matchups.Count == 0)
        {
            _logger.LogInformation("AiOddsNewsService: no upcoming odds available for {League}; no headlines generated.", league ?? "all leagues");
            return new List<NewsItemViewModel>();
        }

        var leagueLabel = string.IsNullOrWhiteSpace(league) ? "across the major US sports leagues" : $"for the {league}";

        var systemPrompt =
            "You are a professional sports betting news editor for a sportsbook content site. " +
            "Using only the upcoming matchups and betting lines provided, write concise, engaging news stories " +
            "focused on the betting angle (spreads, totals, moneylines, key storylines). " +
            "Do not invent injuries, scores, or facts that are not implied by the lines. " +
            "Respond ONLY with a compact JSON array and nothing else. Each element must be an object with exactly these keys: " +
            "\"title\" (string, <= 90 chars), \"excerpt\" (string, 1-2 sentences), and " +
            "\"body\" (string, 2-4 short paragraphs of the full story). Do not wrap the JSON in code fences.";

        var sb = new StringBuilder();
        sb.AppendLine($"Generate up to {Math.Min(matchups.Count, 9)} stories {leagueLabel}.");
        sb.AppendLine("Upcoming matchups and current betting lines:");
        foreach (var line in matchups)
            sb.AppendLine($"- {line}");
        sb.AppendLine("Return the JSON array now.");

        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(systemPrompt),
            new UserChatMessage(sb.ToString())
        };

        List<(string Title, string Excerpt, string Body)> parsed;
        try
        {
            var options = new ChatCompletionOptions { Temperature = 0.8f };
            var response = await _chatClient.CompleteChatAsync(messages, options);
            var raw = response.Value.Content.Count > 0 ? response.Value.Content[0].Text : null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.LogWarning("AiOddsNewsService: empty AI response for {League}.", league ?? "all leagues");
                return new List<NewsItemViewModel>();
            }

            parsed = ParseHeadlines(raw);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AiOddsNewsService: failed to generate headlines for {League}.", league ?? "all leagues");
            return new List<NewsItemViewModel>();
        }

        return await PersistAsync(league, parsed);
    }

    // Saves generated stories, reusing existing rows when the same headline recurs (dedup by hash).
    private async Task<List<NewsItemViewModel>> PersistAsync(string? league, List<(string Title, string Excerpt, string Body)> parsed)
    {
        var leagueCode = league ?? string.Empty;
        var result = new List<NewsStory>();

        foreach (var (title, excerpt, body) in parsed)
        {
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var hash = ComputeHash(leagueCode, title);
            var story = await _db.NewsStories.FirstOrDefaultAsync(s => s.ContentHash == hash);

            if (story is null)
            {
                story = new NewsStory
                {
                    League = leagueCode,
                    Title = title.Trim(),
                    Excerpt = excerpt.Trim(),
                    Body = body.Trim(),
                    ContentHash = hash,
                    PublishedAt = DateTime.UtcNow
                };
                _db.NewsStories.Add(story);
            }
            else
            {
                // Refresh the body/excerpt in case the model produced a richer version.
                story.Excerpt = excerpt.Trim();
                story.Body = body.Trim();
            }

            result.Add(story);
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "AiOddsNewsService: failed to persist generated stories for {League}.", league ?? "all leagues");
            return new List<NewsItemViewModel>();
        }

        return result.Select(ToViewModel).ToList();
    }

    private static NewsItemViewModel ToViewModel(NewsStory s) => new()
    {
        Id = s.Id,
        Title = s.Title,
        Excerpt = s.Excerpt,
        Body = s.Body,
        League = s.League,
        ImageUrl = s.ImageUrl,
        // Always keep readers on our site: link to the internal story Details page.
        ArticleUrl = $"/News/Details/{s.Id}",
        PublishedAt = s.PublishedAt
    };

    private static string ComputeHash(string league, string title)
    {
        var input = $"{league.Trim().ToUpperInvariant()}|{title.Trim().ToLowerInvariant()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes);
    }

    private List<(string Title, string Excerpt, string Body)> ParseHeadlines(string raw)
    {
        var results = new List<(string, string, string)>();

        var json = ExtractJsonArray(raw);
        if (json is null)
        {
            _logger.LogWarning("AiOddsNewsService: could not locate a JSON array in AI response: {Raw}", raw);
            return results;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var title = el.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                var excerpt = el.TryGetProperty("excerpt", out var e) ? e.GetString() ?? string.Empty : string.Empty;
                var body = el.TryGetProperty("body", out var b) ? b.GetString() ?? string.Empty : string.Empty;

                if (string.IsNullOrWhiteSpace(title))
                    continue;

                results.Add((title, excerpt, body));
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "AiOddsNewsService: failed to parse AI headline JSON: {Raw}", raw);
        }

        return results;
    }

    // Isolates the JSON array from any surrounding prose or code fences the model may emit.
    private static string? ExtractJsonArray(string raw)
    {
        var start = raw.IndexOf('[');
        var end = raw.LastIndexOf(']');
        if (start < 0 || end < 0 || end <= start)
            return null;
        return raw.Substring(start, end - start + 1);
    }

    private async Task<List<string>> BuildMatchupSummaryAsync(string? league)
    {
        var lines = new List<string>();

        var leagues = string.IsNullOrWhiteSpace(league)
            ? new[] { "NFL", "NBA", "MLB", "NHL", "CFB", "CBB" }
            : new[] { league.ToUpperInvariant() };

        foreach (var lg in leagues)
        {
            try
            {
                lines.AddRange(await DescribeLeagueAsync(lg));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AiOddsNewsService: failed to load odds for {League}.", lg);
            }
        }

        // Keep the prompt focused; cap the number of matchups passed to the model.
        return lines.Take(24).ToList();
    }

    private async Task<IEnumerable<string>> DescribeLeagueAsync(string league) => league switch
    {
        "NFL" => (await _odds.GetNFLOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        "NBA" => (await _odds.GetNBAOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        "MLB" => (await _odds.GetMLBOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        "NHL" => (await _odds.GetNHLOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        "CFB" => (await _odds.GetCFBOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        "CBB" => (await _odds.GetCBBOddsAsync()).Select(g => Describe(league, g.AwayTeam, g.HomeTeam, g.CommenceTime, g.AwaySpread, g.HomeSpread, g.OverPoint, g.AwayMoneyline, g.HomeMoneyline)),
        _ => Enumerable.Empty<string>()
    };

    private static string Describe(
        string league, string away, string home, DateTime commence,
        string awaySpread, string homeSpread, string total, string awayMl, string homeMl)
    {
        var sb = new StringBuilder();
        sb.Append($"{league}: {away} at {home}");
        if (commence != default)
            sb.Append($" ({commence:ddd MMM d})");

        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(homeSpread))
            details.Add($"spread {home} {homeSpread} / {away} {awaySpread}");
        if (!string.IsNullOrWhiteSpace(total))
            details.Add($"total {total}");
        if (!string.IsNullOrWhiteSpace(homeMl) || !string.IsNullOrWhiteSpace(awayMl))
            details.Add($"ML {away} {awayMl} / {home} {homeMl}");

        if (details.Count > 0)
            sb.Append(" — ").Append(string.Join(", ", details));

        return sb.ToString();
    }

    // Maps the legacy ESPN RSS feed URLs (and plain league codes) to a league code.
    private static string? ResolveLeague(string? feedUrlOrCode)
    {
        if (string.IsNullOrWhiteSpace(feedUrlOrCode))
            return null;

        var value = feedUrlOrCode.Trim().ToUpperInvariant();

        if (value is "NFL" or "NBA" or "MLB" or "NHL" or "CFB" or "CBB")
            return value;

        if (value.Contains("NFL")) return "NFL";
        if (value.Contains("NBA")) return "NBA";
        if (value.Contains("MLB")) return "MLB";
        if (value.Contains("NHL")) return "NHL";
        if (value.Contains("NCF") || value.Contains("CFB") || value.Contains("COLLEGE-FOOTBALL")) return "CFB";
        if (value.Contains("NCB") || value.Contains("CBB") || value.Contains("COLLEGE-BASKETBALL")) return "CBB";

        return null;
    }
}
