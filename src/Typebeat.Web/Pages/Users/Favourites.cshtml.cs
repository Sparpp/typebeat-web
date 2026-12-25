using Dapper;
using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Data;

namespace Typebeat.Web.Pages.Users;

/// <summary>
/// Every map a player has favourited (/users/{id}/favourites), the latest first: where "show all" beside the profile's
/// twelve leads. Reached by id only, like the follower lists, and paged like /watching.
/// </summary>
public sealed class FavouritesModel(Db db) : TypebeatPageModel
{
    private const int page_size = 24;

    /// <summary>The profile the list belongs to.</summary>
    public FollowListModel.ProfileRef Owner { get; private set; } = null!;

    public IReadOnlyList<BeatmapsetCardModel> Sets { get; private set; } = [];

    public int PageNumber { get; private set; } = 1;
    public bool HasPrevious => PageNumber > 1;
    public bool HasNext { get; private set; }

    // [FromQuery] is load-bearing: "page" is Razor Pages' reserved route value (as on /watching).
    public async Task<IActionResult> OnGetAsync(long id, [FromQuery(Name = "page")] int page = 1)
    {
        PageNumber = page < 1 ? 1 : page;

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        var owner = await FollowListModel.OwnerAsync(conn, id);

        if (owner is null)
            return NotFound();

        Owner = owner;

        var sets = await ProfileQueries.FavouritesAsync(conn, id, CurrentUser?.Id ?? 0, page_size + 1, (PageNumber - 1L) * page_size);

        HasNext = sets.Count > page_size;
        if (HasNext)
            sets.RemoveAt(page_size);
        Sets = sets;

        ViewData["Title"] = $"Favourites of {Owner.Username}";
        ViewData["MetaDescription"] = $"{Owner.Username}'s favourites on type!beat";
        // A list of maps that are each indexed on their own, like the follower lists.
        ViewData["NoIndex"] = true;

        return Page();
    }
}
