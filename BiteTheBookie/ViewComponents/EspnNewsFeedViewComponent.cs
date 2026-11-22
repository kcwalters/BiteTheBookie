using BiteTheBookie.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace BiteTheBookie.ViewComponents;

public class EspnNewsFeedViewComponent : ViewComponent
{
    private readonly INewsService _news;

    public EspnNewsFeedViewComponent(INewsService news)
    {
        _news = news;
    }

    public async Task<IViewComponentResult> InvokeAsync(int count = 10, string league = "")
    {
        var leagueCode = (league ?? string.Empty).Trim().ToUpperInvariant();

        var items = string.IsNullOrEmpty(leagueCode)
            ? await _news.GetLatestNewsAsync(count)
            : await _news.GetLatestNewsAsync(leagueCode, count);

        ViewData["NewsTitle"] = string.IsNullOrWhiteSpace(leagueCode)
            ? "Headlines"
            : $"{leagueCode} Headlines";

        return View(items);
    }
}
