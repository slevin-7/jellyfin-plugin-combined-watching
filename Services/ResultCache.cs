using System.Collections.Concurrent;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;

namespace Jellyfin.Plugin.CombinedWatching.Services;

/// <summary>
/// Keeps the finished row per user and request shape. Dropped for a user when their
/// watch state changes, for everyone when the library changes, and after <see cref="MaxAge"/> anyway.
/// </summary>
public sealed class ResultCache : IDisposable
{
    /// <summary>Safety net in case a change slips past the events.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<(Guid UserId, string Shape), (DateTime Created, QueryResult<BaseItemDto> Result)> _entries = new();
    private readonly ConcurrentDictionary<Guid, long> _userGeneration = new();
    private readonly IUserDataManager _userDataManager;
    private readonly ILibraryManager _libraryManager;
    private long _libraryGeneration;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResultCache"/> class.
    /// </summary>
    public ResultCache(IUserDataManager userDataManager, ILibraryManager libraryManager)
    {
        _userDataManager = userDataManager;
        _libraryManager = libraryManager;
        _userDataManager.UserDataSaved += OnUserDataSaved;
        _libraryManager.ItemAdded += OnLibraryChanged;
        _libraryManager.ItemUpdated += OnLibraryChanged;
        _libraryManager.ItemRemoved += OnLibraryChanged;
    }

    /// <summary>Returns a cached row if it is still fresh.</summary>
    public bool TryGet(Guid userId, string shape, out QueryResult<BaseItemDto> result)
    {
        if (_entries.TryGetValue((userId, shape), out var e) && DateTime.UtcNow - e.Created < MaxAge)
        {
            result = e.Result;
            return true;
        }

        result = null!;
        return false;
    }

    /// <summary>Change counter to take before running the queries; hand it to <see cref="Set"/>.</summary>
    public (long Library, long User) Version(Guid userId)
        => (Interlocked.Read(ref _libraryGeneration), _userGeneration.GetValueOrDefault(userId));

    /// <summary>Stores a row unless something changed since <paramref name="version"/> was taken.</summary>
    public void Set(Guid userId, string shape, (long Library, long User) version, QueryResult<BaseItemDto> result)
    {
        _entries[(userId, shape)] = (DateTime.UtcNow, result);
        if (Version(userId) != version)
        {
            _entries.TryRemove((userId, shape), out _);
        }
    }

    /// <summary>Drops every entry of one user.</summary>
    public void InvalidateUser(Guid userId)
    {
        _userGeneration.AddOrUpdate(userId, 1, (_, v) => v + 1);
        foreach (var key in _entries.Keys.Where(k => k.UserId == userId))
        {
            _entries.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _libraryManager.ItemAdded -= OnLibraryChanged;
        _libraryManager.ItemUpdated -= OnLibraryChanged;
        _libraryManager.ItemRemoved -= OnLibraryChanged;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e) => InvalidateUser(e.UserId);

    private void OnLibraryChanged(object? sender, ItemChangeEventArgs e)
    {
        Interlocked.Increment(ref _libraryGeneration);
        _entries.Clear();
    }
}
