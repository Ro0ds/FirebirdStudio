using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;
using System.Text.Json;

namespace FirebirdStudio.Desktop.Services;

internal enum SqlLibraryKind { Bookmark, Snippet }

internal sealed record SqlLibraryEntry(Guid Id, SqlLibraryKind Kind, string Name, string Sql)
{
    public string? Keyword { get; init; }
    public bool IsScript { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool BuiltIn => Id == Guid.Empty;
}

internal sealed class SqlLibraryStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SqlLibraryStore(string? path = null)
    {
        if (path is not null)
        {
            _path = Path.GetFullPath(path);
            return;
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            throw new InvalidOperationException("The operating system did not provide an application data directory.");
        _path = Path.Combine(appData, "FirebirdStudio", "sql-library.json");
    }

    public async Task<IReadOnlyList<SqlLibraryEntry>> LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await ReadAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static readonly string[] BuiltInKeywords = ["current-time", "user-tables", "table-columns"];

    public static string SuggestKeyword(string name)
    {
        var words = System.Text.RegularExpressions.Regex.Split(name.ToLowerInvariant(), "[^a-z0-9_-]+");
        var keyword = string.Join("-", words.Where(word => word.Length > 0));
        return keyword.Length == 0 ? "sql" : keyword[..Math.Min(keyword.Length, 60)];
    }

    public static bool IsValidKeyword(string keyword) =>
        keyword.Length is > 0 and <= 60 && keyword.All(SqlCompletionCatalog.IsSlashKeywordCharacter);

    public Task SaveAsync(SqlLibraryEntry entry) => ChangeAsync(entries =>
    {
        if (entry.Keyword is not { } keyword || !IsValidKeyword(keyword))
            throw new InvalidOperationException(T("SqlLibraryKeywordInvalid"));
        if (BuiltInKeywords.Contains(keyword, StringComparer.OrdinalIgnoreCase) ||
            entries.Any(item => item.Id != entry.Id && string.Equals(item.Keyword, keyword, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(T("SqlLibraryKeywordTaken", keyword));

        entries.RemoveAll(item => item.Id == entry.Id);
        entries.Add(entry);
    });

    public Task DeleteAsync(Guid id) => ChangeAsync(entries => entries.RemoveAll(item => item.Id == id));

    private async Task<List<SqlLibraryEntry>> ReadAsync()
    {
        if (!File.Exists(_path))
            return [];
        await using var stream = File.OpenRead(_path);
        var entries = await JsonSerializer.DeserializeAsync<List<SqlLibraryEntry>>(stream, JsonOptions).ConfigureAwait(false);
        if (entries is null || entries.Any(item => item is null || item.BuiltIn || !Enum.IsDefined(item.Kind) ||
            string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Sql)) ||
            entries.Select(item => item.Id).Distinct().Count() != entries.Count)
            throw new InvalidDataException("The SQL library file contains invalid entries.");
        var used = new HashSet<string>(BuiltInKeywords, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(entry => entry.Keyword is not null))
            if (!IsValidKeyword(entry.Keyword!) || !used.Add(entry.Keyword!))
                throw new InvalidDataException("The SQL library file contains invalid or duplicate shortcuts.");

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Keyword is not null)
                continue;

            var prefix = SuggestKeyword(entries[i].Name);
            var keyword = prefix;
            for (var suffix = 2; !used.Add(keyword); suffix++)
            {
                var ending = $"-{suffix}";
                keyword = prefix[..Math.Min(prefix.Length, 60 - ending.Length)] + ending;
            }
            entries[i] = entries[i] with { Keyword = keyword };
        }
        return entries;
    }

    private async Task ChangeAsync(Action<List<SqlLibraryEntry>> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync().ConfigureAwait(false);
            change(entries);
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $".sql-library.{Guid.NewGuid():N}.tmp");
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                await using (var stream = new FileStream(temporaryPath, options))
                    await JsonSerializer.SerializeAsync(stream, entries, JsonOptions).ConfigureAwait(false);
                File.Move(temporaryPath, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
