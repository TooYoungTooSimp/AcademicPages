using System.Text.Json;
using Markdig;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AcademicPages.Services;

public interface IContentService
{
    SiteMetadata GetSiteMetadata();
    List<string> GetCategories();
    PageContent GetPageContent(string? category, string slug);
    void Reload();
}

public record SiteMetadata(
    string Name,
    string Description,
    string Bio,
    string Location,
    string Avatar,
    List<SocialLink> Socials
);

public record SocialLink(string Platform, string Url, string Icon);

public record PageContent(
    string Title,
    string HtmlContent,
    Dictionary<string, object> Metadata
);

public class FileSystemContentService : IContentService
{
    private readonly IConfiguration _configuration;
    private string _assetsRoot = string.Empty;
    private readonly IDeserializer _yamlDeserializer;
    private readonly MarkdownPipeline _pipeline;

    public FileSystemContentService(IConfiguration configuration)
    {
        _configuration = configuration;
        _yamlDeserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();

        _pipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .Build();

        Reload();
    }

    public void Reload()
    {
        var assetsDir = _configuration["ContentSettings:AssetsDirectory"];
        Console.WriteLine($"[FileSystemContentService] Configured AssetsDirectory: {assetsDir}");
        
        if (!string.IsNullOrEmpty(assetsDir) && Directory.Exists(assetsDir))
        {
            _assetsRoot = assetsDir;
        }
        else
        {
            _assetsRoot = assetsDir ?? string.Empty;
            Console.WriteLine($"[FileSystemContentService] Configured assets directory does not exist: {_assetsRoot}");
        }
        
        Console.WriteLine($"[FileSystemContentService] assetsRoot: {_assetsRoot}");
        if (Directory.Exists(_assetsRoot))
        {
            var categories = GetCategories();
            Console.WriteLine($"[FileSystemContentService] categories: {string.Join(", ", categories)}");
        }
    }

    public SiteMetadata GetSiteMetadata()
    {
        var path = Path.Combine(_assetsRoot, "metadata.json");
        if (!File.Exists(path)) return new SiteMetadata("Unknown", "", "", "", "", []);

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<SiteMetadata>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) 
               ?? new SiteMetadata("Unknown", "", "", "", "", []);
    }

    public List<string> GetCategories()
    {
        if (!Directory.Exists(_assetsRoot)) return [];

        var categories = Directory.GetDirectories(_assetsRoot)
            .Select(dir => new { Name = Path.GetFileName(dir), Path = dir })
            .Where(d => d.Name is not null && !d.Name.StartsWith('_'))
            .OrderBy(d => d.Name)
            .ToList();

        // Only include categories that have an index.md
        return [.. categories.Where(d => File.Exists(Path.Combine(d.Path, "index.md"))).Select(d => d.Name!)];
    }

    public PageContent GetPageContent(string? category, string slug)
    {
        // Handle root content (empty category)
        if (string.IsNullOrEmpty(category))
        {
            return GetRootContent();
        }

        var fileName = slug == "index" ? "index.md" : $"{slug}.md";
        var filePath = Path.Combine(_assetsRoot, category, fileName);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Content not found: {filePath}");
        }

        var content = File.ReadAllText(filePath);
        
        string body = content;
        var metadata = new Dictionary<string, object>();

        if (content.StartsWith("---"))
        {
            var parts = content.Split("---", 3);
            if (parts.Length >= 3)
            {
                var yaml = parts[1];
                body = parts[2];
                
                try 
                {
                    var parsedYaml = _yamlDeserializer.Deserialize<Dictionary<string, object>>(yaml);
                    if (parsedYaml != null)
                    {
                        foreach (var kvp in parsedYaml)
                        {
                            metadata[kvp.Key] = kvp.Value;
                        }
                    }
                }
                catch { /* Ignore YAML errors */ }
            }
        }

        var html = Markdown.ToHtml(body, _pipeline);
        var title = metadata.ContainsKey("title") ? metadata["title"]?.ToString() : slug;

        return new PageContent(title ?? slug, html, metadata);
    }

    private PageContent GetRootContent()
    {
        var filePath = Path.Combine(_assetsRoot, "index.md");

        if (!File.Exists(filePath))
        {
            return new PageContent("Home", "<p>Welcome to the academic portal.</p>", new Dictionary<string, object> { ["title"] = "Home" });
        }

        var content = File.ReadAllText(filePath);
        
        string body = content;
        var metadata = new Dictionary<string, object>();

        if (content.StartsWith("---"))
        {
            var parts = content.Split("---", 3);
            if (parts.Length >= 3)
            {
                var yaml = parts[1];
                body = parts[2];
                
                try 
                {
                    var parsedYaml = _yamlDeserializer.Deserialize<Dictionary<string, object>>(yaml);
                    if (parsedYaml != null)
                    {
                        foreach (var kvp in parsedYaml)
                        {
                            metadata[kvp.Key] = kvp.Value;
                        }
                    }
                }
                catch { /* Ignore YAML errors */ }
            }
        }

        var html = Markdown.ToHtml(body, _pipeline);
        var title = metadata.ContainsKey("title") ? metadata["title"]?.ToString() : "Home";

        return new PageContent(title ?? "Home", html, metadata);
    }
}
