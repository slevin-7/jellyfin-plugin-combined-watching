using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.CombinedWatching.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using User = Jellyfin.Database.Implementations.Entities.User;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CombinedWatching.Api;

/// <summary>
/// API controller that returns merged Continue Watching + Next Up items.
/// </summary>
[ApiController]
[Route("CombinedWatching")]
[Authorize]
public class CombinedWatchingController : ControllerBase
{
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ITVSeriesManager _tvSeriesManager;
    private readonly IDtoService _dtoService;
    private readonly IUserDataManager _userDataManager;
    private readonly ResultCache _cache;
    private readonly ILogger<CombinedWatchingController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CombinedWatchingController"/> class.
    /// </summary>
    public CombinedWatchingController(
        IUserManager userManager,
        ILibraryManager libraryManager,
        ITVSeriesManager tvSeriesManager,
        IDtoService dtoService,
        IUserDataManager userDataManager,
        ResultCache cache,
        ILogger<CombinedWatchingController> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _tvSeriesManager = tvSeriesManager;
        _dtoService = dtoService;
        _userDataManager = userDataManager;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Gets the combined watching items (Continue Watching + Next Up merged and sorted by recency).
    /// </summary>
    [HttpGet("Items")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<QueryResult<BaseItemDto>> GetCombinedItems(
        [FromQuery] Guid? userId,
        [FromQuery] int limit = 24,
        [FromQuery] ItemFields[]? fields = null,
        [FromQuery] Guid? parentId = null,
        [FromQuery] bool enableImages = true,
        [FromQuery] int? imageTypeLimit = null,
        [FromQuery] bool enableUserData = true)
    {
        var config = CombinedWatchingPlugin.Instance?.Configuration;
        if (config is null || !config.Enabled)
        {
            return new QueryResult<BaseItemDto>();
        }

        var resolvedUserId = userId ?? GetAuthenticatedUserId();
        if (resolvedUserId == Guid.Empty)
        {
            return Unauthorized("Unable to determine user identity.");
        }

        var user = _userManager.GetUserById(resolvedUserId);
        if (user is null)
        {
            return NotFound("User not found.");
        }

        var dtoOptions = new DtoOptions
        {
            Fields = fields ?? Array.Empty<ItemFields>(),
            EnableImages = enableImages,
            EnableUserData = enableUserData
        };

        if (imageTypeLimit.HasValue)
        {
            dtoOptions.ImageTypeLimit = imageTypeLimit.Value;
        }

        var effectiveLimit = Math.Min(limit, config.MaxItems);
        var shape = string.Join(
            '|',
            effectiveLimit,
            parentId,
            enableImages,
            imageTypeLimit,
            enableUserData,
            config.MaxDaysForNextUp,
            string.Join(',', dtoOptions.Fields));
        if (_cache.TryGet(user.Id, shape, out var cached))
        {
            return cached;
        }

        var version = _cache.Version(user.Id);

        // The three lookups are independent, so run them side by side; each one handles its own failure.
        var resumeTask = Task.Run(() => Safe("Resume", () => _libraryManager.GetItemsResult(new InternalItemsQuery(user)
        {
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            IsResumable = true,
            Limit = effectiveLimit,
            // Same shape as Jellyfin's own /UserItems/Resume: a single media type keeps the SQL on its index
            // (Video+Audio or an item-type list made this query 4-6x slower), and the total count is never used.
            MediaTypes = new[] { MediaType.Video },
            Recursive = true,
            EnableTotalRecordCount = false,
            DtoOptions = dtoOptions,
            IsVirtualItem = false,
            ParentId = parentId ?? Guid.Empty
        }).Items));

        var nextUpTask = Task.Run(() => Safe("NextUp", () =>
        {
            var nextUpQuery = new NextUpQuery
            {
                User = user,
                Limit = effectiveLimit,
                EnableTotalRecordCount = false,
                EnableResumable = true,
                EnableRewatching = false,
                NextUpDateCutoff = DateTime.UtcNow.AddDays(-config.MaxDaysForNextUp)
            };

            if (parentId.HasValue)
            {
                nextUpQuery.ParentId = parentId;
            }

            return _tvSeriesManager.GetNextUp(nextUpQuery, dtoOptions).Items;
        }));

        // At most 2 * limit series can appear in the row; their last played date is among the most recent plays.
        var seriesDatesTask = Task.Run(() => PrefetchSeriesDates(user, effectiveLimit * 4));

        Task.WaitAll(resumeTask, nextUpTask, seriesDatesTask);

        var seenIds = new HashSet<Guid>();
        var allItems = resumeTask.Result.Concat(nextUpTask.Result).Where(i => seenIds.Add(i.Id)).ToList();
        _logger.LogDebug("CombinedWatching: Resume {Resume}, NextUp {NextUp}", resumeTask.Result.Count, nextUpTask.Result.Count);
        var seriesDates = seriesDatesTask.Result;

        // 4. Assign sort dates
        var itemsWithDates = allItems
            .Select(item => (Item: item, SortDate: GetSortDate(user, item, seriesDates)))
            .ToList();

        // 5. Sort ALL items by date descending and take limit
        var sorted = itemsWithDates
            .OrderByDescending(x => x.SortDate)
            .ToList();

        var minDateCount = sorted.Count(x => x.SortDate == DateTime.MinValue);
        if (minDateCount > 0)
        {
            _logger.LogWarning("CombinedWatching: {Count} items have DateTime.MinValue sort date (will be at bottom)", minDateCount);
        }

        var finalItems = sorted
            .Take(effectiveLimit)
            .Select(x => x.Item)
            .ToArray();

        var episodeCount = finalItems.OfType<Episode>().Count();
        var movieCount = finalItems.Length - episodeCount;
        _logger.LogInformation("CombinedWatching: Returning {Count} combined items ({MovieCount} movies/videos, {EpisodeCount} episodes)", finalItems.Length, movieCount, episodeCount);

        // 4. Convert to DTOs
        var dtos = _dtoService.GetBaseItemDtos(finalItems, dtoOptions, user);

        var result = new QueryResult<BaseItemDto>
        {
            Items = dtos,
            TotalRecordCount = dtos.Count
        };
        _cache.Set(user.Id, shape, version, result);
        return result;
    }

    private IReadOnlyList<BaseItem> Safe(string name, Func<IReadOnlyList<BaseItem>> query)
    {
        try
        {
            return query();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CombinedWatching: {Name} query failed", name);
            return Array.Empty<BaseItem>();
        }
    }

    /// <summary>
    /// Empty result; the web client's NextUp XHR is redirected here (XHR can't be answered client-side like fetch).
    /// </summary>
    [HttpGet("Empty")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetEmpty() => new { Items = Array.Empty<object>(), TotalRecordCount = 0, StartIndex = 0 };

    /// <summary>
    /// Gets the plugin configuration for the client.
    /// </summary>
    [HttpGet("Config")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetConfig()
    {
        var config = CombinedWatchingPlugin.Instance?.Configuration;
        return new
        {
            enabled = config?.Enabled ?? false,
            maxItems = config?.MaxItems ?? 24,
            sectionTitle = config?.SectionTitle ?? "Weiterschauen"
        };
    }

    /// <summary>
    /// Gets the best sort date for an item.
    /// For resume items: when the user last played them.
    /// For NextUp items: when the user last played that series.
    /// </summary>
    /// <summary>
    /// Prefetches the last played date per series in a single query, so GetSortDate
    /// doesn't need one query per NextUp episode.
    /// </summary>
    private Dictionary<Guid, DateTime> PrefetchSeriesDates(User user, int recentPlays)
    {
        var result = new Dictionary<Guid, DateTime>();

        // Single query: get the most recently played episode per series
        try
        {
            var playedEpisodes = _libraryManager.GetItemsResult(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsPlayed = true,
                OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
                Limit = recentPlays,
                Recursive = true,
                EnableTotalRecordCount = false,
                IsVirtualItem = false
            });

            foreach (var ep in playedEpisodes.Items.OfType<Episode>())
            {
                if (ep.Series is null || result.ContainsKey(ep.Series.Id))
                {
                    continue;
                }

                var epData = _userDataManager.GetUserData(user, ep);
                if (epData?.LastPlayedDate is not null)
                {
                    result[ep.Series.Id] = epData.LastPlayedDate.Value;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CombinedWatching: Failed to prefetch series dates");
        }

        return result;
    }

    private DateTime GetSortDate(User user, BaseItem item, Dictionary<Guid, DateTime> seriesDates)
    {
        // Try the item's own last played date first
        var userData = _userDataManager.GetUserData(user, item);
        if (userData?.LastPlayedDate is not null)
        {
            return userData.LastPlayedDate.Value;
        }

        // For episodes, use prefetched series dates
        if (item is Episode episode && episode.Series is not null)
        {
            if (seriesDates.TryGetValue(episode.Series.Id, out var seriesDate))
            {
                return seriesDate;
            }

            // Fallback: series' own user data
            var seriesData = _userDataManager.GetUserData(user, episode.Series);
            if (seriesData?.LastPlayedDate is not null)
            {
                return seriesData.LastPlayedDate.Value;
            }
        }

        // Last resort: use item's DateCreated so it doesn't get sorted to the very bottom
        if (item.DateCreated != default)
        {
            return item.DateCreated;
        }

        return DateTime.MinValue;
    }

    private Guid GetAuthenticatedUserId()
    {
        var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrEmpty(userIdClaim) && Guid.TryParse(userIdClaim, out var parsed))
        {
            return parsed;
        }

        userIdClaim = User.FindFirstValue("Jellyfin-UserId");
        if (!string.IsNullOrEmpty(userIdClaim) && Guid.TryParse(userIdClaim, out parsed))
        {
            return parsed;
        }

        return Guid.Empty;
    }
}
