using System.Collections.Concurrent;
using System.Text.Json;
using Markdig;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AcademicPages.Services;

internal interface IContentService
{
    SiteMetadata GetSiteMetadata();
    IReadOnlyList<string> GetCategories();
    PageContent GetPageContent(string? category, string slug);
}

internal record SiteMetadata(
    string Name,
    string Description,
    string Bio,
    string Location,
    string Avatar,
    IReadOnlyList<SocialLink> Socials
);

internal record SocialLink(string Platform, Uri Url, string Icon);

internal record PageContent(
    string Title,
    string HtmlContent,
    Dictionary<string, object> Metadata
);

internal sealed class FileSystemContentService : IContentService, IDisposable
{
    private readonly IMemoryCache _cache;
    private readonly ILogger<FileSystemContentService> _logger;
    private readonly IDeserializer _yamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();
    private readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _tokens = new(
        StringComparer.OrdinalIgnoreCase);
    private readonly Lock _tokenLock = new();
    private readonly string _assetsRoot;

    private FileSystemWatcher? _watcher;
    private bool _disposed;

    public FileSystemContentService(
        IConfiguration configuration,
        IMemoryCache cache,
        ILogger<FileSystemContentService> logger)
    {
        _cache = cache;
        _logger = logger;

        var assetsDir = configuration["ContentSettings:AssetsDirectory"];
        if (string.IsNullOrWhiteSpace(assetsDir))
        {
            _logger.LogCritical("ContentSettings:AssetsDirectory is not configured");
            throw new InvalidOperationException("ContentSettings:AssetsDirectory is not configured.");
        }

        _assetsRoot = Path.GetFullPath(assetsDir);

        if (!Directory.Exists(_assetsRoot))
        {
            _logger.LogWarning("Assets directory does not exist: {Path}. Content will not be served.", _assetsRoot);
        }
        else
        {
            _watcher = new FileSystemWatcher(_assetsRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName
            };

            _watcher.Changed += OnWatcherEvent;
            _watcher.Created += OnWatcherEvent;
            _watcher.Deleted += OnWatcherEvent;
            _watcher.Renamed += OnWatcherRenamed;
            _watcher.EnableRaisingEvents = true;

            _logger.LogInformation("Watching content directory: {Path}", _assetsRoot);
        }
    }

    // --- Path validation ---

    private string ResolveAndValidatePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(_assetsRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Path is outside the content root: {path}");
        }
        return full;
    }

    // --- Per-path token management ---

    private CancellationTokenSource GetOrCreateToken(string path)
    {
        return _tokens.GetOrAdd(path, _ => new CancellationTokenSource());
    }

    private void InvalidatePath(string path)
    {
        lock (_tokenLock)
        {
            if (_tokens.TryRemove(path, out var old))
            {
                try
                {
                    old.Cancel();
                }
                finally
                {
                    old.Dispose();
                }
            }

            _tokens[path] = new CancellationTokenSource();
        }

        _logger.LogDebug("Invalidated cache for: {Path}", path);
    }

    // --- Watcher handlers ---

    private void OnWatcherEvent(object? sender, FileSystemEventArgs e)
    {
        try
        {
            var path = e.FullPath;
            var ext = Path.GetExtension(e.Name);

            InvalidatePath(path);

            if ((e.Name.IEq("index.md")
                 && e.ChangeType is WatcherChangeTypes.Created or WatcherChangeTypes.Deleted)
                || (ext.NE() && Path.GetDirectoryName(path).IEq(_assetsRoot)))
            {
                InvalidatePath(_assetsRoot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Error handling file system event for {Path}", e.FullPath);
        }
    }

    private void OnWatcherRenamed(object? sender, RenamedEventArgs e)
    {
        try
        {
            var oldExt = Path.GetExtension(e.OldName);
            var newExt = Path.GetExtension(e.Name);

            var oldIsIndex = e.OldName.IEq("index.md");
            var newIsIndex = e.Name.IEq("index.md");

            if (oldIsIndex || newIsIndex)
            {
                if (oldIsIndex) InvalidatePath(e.OldFullPath);
                if (newIsIndex) InvalidatePath(e.FullPath);
                InvalidatePath(_assetsRoot);
            }

            if (oldExt is ".md" || e.OldName.IEq("metadata.json"))
            {
                InvalidatePath(e.OldFullPath);
            }
            if (newExt is ".md" || e.Name.IEq("metadata.json"))
            {
                InvalidatePath(e.FullPath);
            }

            if (oldExt.NE()
                && Path.GetDirectoryName(e.OldFullPath).IEq(_assetsRoot))
            {
                InvalidatePath(_assetsRoot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Error handling rename from {OldPath} to {NewPath}", e.OldFullPath, e.FullPath);
        }
    }

    // --- Cache helpers ---

    private static MemoryCacheEntryOptions CacheOptions(CancellationToken token)
    {
        var opts = new MemoryCacheEntryOptions();
        opts.AddExpirationToken(new CancellationChangeToken(token));
        opts.Priority = CacheItemPriority.Normal;
        return opts;
    }

    // --- IContentService ---

    public SiteMetadata GetSiteMetadata()
    {
        var path = Path.Combine(_assetsRoot, "metadata.json");
        var cts = GetOrCreateToken(path);
        var token = cts.Token;

        if (_cache.TryGetValue(path, out var cached)
            && cached is SiteMetadata hit
            && !token.IsCancellationRequested)
            return hit;

        var json = File.ReadAllText(path);
        var result = JsonSerializer.Deserialize<SiteMetadata>(json, JsonSerializerOptions.Web)
                     ?? throw new JsonException($"Failed to deserialize {path}");

        _cache.Set(path, result, CacheOptions(token));
        return result;
    }

    public IReadOnlyList<string> GetCategories()
    {
        var cts = GetOrCreateToken(_assetsRoot);
        var token = cts.Token;

        if (_cache.TryGetValue(_assetsRoot, out var cached)
            && cached is List<string> hit
            && !token.IsCancellationRequested)
            return hit;

        if (!Directory.Exists(_assetsRoot))
        {
            _logger.LogWarning("Assets directory not found: {Path}", _assetsRoot);
            return [];
        }

        var result = Directory.GetDirectories(_assetsRoot)
            .Select(dir => Path.GetFileName(dir))
            .Where(n => !(n ?? "").StartsWith('_'))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Where(n => File.Exists(Path.Combine(_assetsRoot, n!, "index.md")))
            .ToList();

        _cache.Set(_assetsRoot, result, CacheOptions(token));
        return result;
    }

    public PageContent GetPageContent(string? category, string slug)
    {
        var targetPath = ResolveAndValidatePath(Path.Combine(_assetsRoot, category ?? "", $"{slug}.md"));

        if (!File.Exists(targetPath))
        {
            _logger.LogWarning("Page not found: {Path}", targetPath);
            throw new FileNotFoundException($"Content not found: {category}/{slug}");
        }

        return GetOrParsePage(targetPath, slug);
    }

    private PageContent GetOrParsePage(string filePath, string fallbackTitle)
    {
        var cts = GetOrCreateToken(filePath);
        var token = cts.Token;

        if (_cache.TryGetValue(filePath, out var cached)
            && cached is PageContent hit
            && !token.IsCancellationRequested)
            return hit;

        var result = ParseMarkdown(filePath, fallbackTitle);
        _cache.Set(filePath, result, CacheOptions(token));
        return result;
    }

    private PageContent ParseMarkdown(string filePath, string fallbackTitle)
    {
        var content = File.ReadAllText(filePath);
        string body = content;
        var metadata = new Dictionary<string, object>();

        if (content.StartsWith("---", StringComparison.Ordinal))
        {
            var parts = content.Split("---", 3);
            if (parts.Length >= 3)
            {
                try
                {
                    var parsed = _yamlDeserializer.Deserialize<Dictionary<string, object>>(parts[1]);
                    if (parsed != null)
                    {
                        foreach (var kvp in parsed)
                        {
                            metadata[kvp.Key] = NormalizeYamlValue(kvp.Value);
                        }
                    }
                }
                catch (Exception ex) when (ex is YamlException or JsonException)
                {
                    _logger.LogWarning(ex, "Failed to parse YAML front matter in {Path}", filePath);
                }

                body = parts[2];
            }
        }

        var html = Markdown.ToHtml(body, _pipeline);
        return new PageContent(
            metadata.GetValueOrDefault("title")?.ToString() ?? fallbackTitle,
            html, metadata);
    }

    private static object NormalizeYamlValue(object value)
    {
        return value switch
        {
            JsonElement je => NormalizeJsonElement(je),
            _ => value
        };
    }

    private static object NormalizeJsonElement(JsonElement je)
    {
        return je.ValueKind switch
        {
            JsonValueKind.String => je.GetString() ?? "",
            JsonValueKind.Number => je.TryGetInt64(out var l) ? l : je.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => "",
            JsonValueKind.Array => je.EnumerateArray().Select(NormalizeJsonElement).ToList(),
            JsonValueKind.Object => je.EnumerateObject().ToDictionary(p => p.Name, p => NormalizeJsonElement(p.Value)),
            _ => je.ToString()
        };
    }

    // --- Disposal ---

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            _watcher?.Dispose();
            _watcher = null;

            lock (_tokenLock)
            {
                foreach (var cts in _tokens.Values)
                {
                    try
                    {
                        cts.Cancel();
                        cts.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                _tokens.Clear();
            }

            _logger.LogInformation("FileSystemContentService disposed");
        }

        _disposed = true;
    }
}

internal static class StringHelper
{
    public static bool IEq(this string? value, string? other)
        => string.Equals(value, other, StringComparison.OrdinalIgnoreCase);

    public static bool NE(this string? value)
        => string.IsNullOrEmpty(value);
}
