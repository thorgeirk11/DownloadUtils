using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using HtmlAgilityPack;

namespace DownloadUtils;

public static partial class Program
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly string DownloadFolder = Path.Combine(Directory.GetCurrentDirectory(), "downloads");

    public static async Task Main(string[] args)
    {
        Console.WriteLine("=== Instagram Downloader ===");
        Console.WriteLine();

        string? url = args.Length > 0 ? args[0] : null;

        if (string.IsNullOrWhiteSpace(url))
        {
            Console.Write("Enter Instagram URL: ");
            url = Console.ReadLine();
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            Console.WriteLine("Error: No URL provided.");
            return;
        }

        url = NormalizeUrl(url);
        if (!IsValidInstagramUrl(url))
        {
            Console.WriteLine("Error: Not a valid Instagram post/reel URL.");
            return;
        }

        Directory.CreateDirectory(DownloadFolder);
        Console.WriteLine($"Download folder: {DownloadFolder}");
        Console.WriteLine($"Fetching: {url}");
        Console.WriteLine();

        try
        {
            var mediaItems = await ExtractMediaUrls(url);

            if (mediaItems.Count == 0)
            {
                Console.WriteLine("No media found. Instagram may require login for this content.");
                Console.WriteLine("Tip: Try with a public post, or set the IG_SESSION_ID environment variable.");
                return;
            }

            Console.WriteLine($"Found {mediaItems.Count} media item(s).");
            Console.WriteLine();

            var shortcode = ExtractShortcode(url) ?? "unknown";

            for (int i = 0; i < mediaItems.Count; i++)
            {
                var item = mediaItems[i];
                var extension = item.Type == MediaType.Video ? ".mp4" : ".jpg";
                var filename = mediaItems.Count == 1
                    ? $"{shortcode}{extension}"
                    : $"{shortcode}_{i + 1}{extension}";

                var filePath = Path.Combine(DownloadFolder, filename);
                Console.Write($"  Downloading [{i + 1}/{mediaItems.Count}] {filename}...");

                await DownloadFile(item.Url, filePath);
                Console.WriteLine(" Done!");
            }

            Console.WriteLine();
            Console.WriteLine($"All downloads complete! Files saved to: {DownloadFolder}");
        }
        catch (HttpRequestException ex)
        {
            Console.WriteLine($"HTTP Error: {ex.Message}");
            Console.WriteLine("The post may be private or Instagram is blocking the request.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
        }
    }

    private static async Task<List<MediaItem>> ExtractMediaUrls(string url)
    {
        var graphqlItems = await TryGraphqlApi(url);
        if (graphqlItems.Count > 0)
            return graphqlItems;

        var htmlItems = await TryHtmlMetaTags(url);
        if (htmlItems.Count > 0)
            return htmlItems;

        var embeddedItems = await TryEmbeddedJson(url);
        if (embeddedItems.Count > 0)
            return embeddedItems;

        return [];
    }

    private static async Task<List<MediaItem>> TryGraphqlApi(string url)
    {
        var items = new List<MediaItem>();
        var shortcode = ExtractShortcode(url);
        if (shortcode == null) return items;

        try
        {
            // First visit Instagram to get CSRF token cookie
            var pageRequest = new HttpRequestMessage(HttpMethod.Get, "https://www.instagram.com/");
            var pageResponse = await Http.SendAsync(pageRequest);

            string? csrfToken = null;
            if (pageResponse.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                foreach (var cookie in cookies)
                {
                    var match = CsrfTokenRegex().Match(cookie);
                    if (match.Success)
                    {
                        csrfToken = match.Groups[1].Value;
                        break;
                    }
                }
            }

            // Use GraphQL query endpoint with doc_id
            var variables = JsonSerializer.Serialize(new { shortcode });
            var body = $"doc_id=8845758582119845&variables={Uri.EscapeDataString(variables)}";

            var request = new HttpRequestMessage(HttpMethod.Post, "https://www.instagram.com/graphql/query/");
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
            request.Headers.Add("X-IG-App-ID", "936619743392459");
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.Add("Referer", "https://www.instagram.com/");
            if (csrfToken != null)
                request.Headers.Add("X-CSRFToken", csrfToken);

            var sessionId = Environment.GetEnvironmentVariable("IG_SESSION_ID");
            if (!string.IsNullOrEmpty(sessionId))
            {
                request.Headers.Add("Cookie", $"sessionid={sessionId}");
            }

            var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return items;

            var json = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Parse response: data.xdt_shortcode_media
            if (root.TryGetProperty("data", out var data) &&
                data.TryGetProperty("xdt_shortcode_media", out var media))
            {
                items = ExtractFromXdtMedia(media);
            }
            // Legacy format fallback
            else if (root.TryGetProperty("graphql", out var graphql) &&
                graphql.TryGetProperty("shortcode_media", out var legacyMedia))
            {
                items = ExtractFromShortcodeMedia(legacyMedia);
            }
            else if (root.TryGetProperty("items", out var apiItems) && apiItems.GetArrayLength() > 0)
            {
                items = ExtractFromApiItems(apiItems);
            }
        }
        catch
        {
            // Fall through to next strategy
        }

        return items;
    }

    private static List<MediaItem> ExtractFromXdtMedia(JsonElement media)
    {
        var items = new List<MediaItem>();
        var typename = media.GetProperty("__typename").GetString() ?? "";

        if (typename.Contains("Sidecar", StringComparison.OrdinalIgnoreCase))
        {
            if (media.TryGetProperty("edge_sidecar_to_children", out var sidecar) &&
                sidecar.TryGetProperty("edges", out var edges))
            {
                foreach (var edge in edges.EnumerateArray())
                {
                    var node = edge.GetProperty("node");
                    items.Add(ExtractSingleXdtMedia(node));
                }
            }
        }
        else
        {
            items.Add(ExtractSingleXdtMedia(media));
        }

        return items;
    }

    private static MediaItem ExtractSingleXdtMedia(JsonElement node)
    {
        if (node.TryGetProperty("is_video", out var isVideoProp) && isVideoProp.GetBoolean())
        {
            if (node.TryGetProperty("video_url", out var videoUrl))
            {
                return new MediaItem(videoUrl.GetString()!, MediaType.Video);
            }
        }

        if (node.TryGetProperty("display_url", out var displayUrl))
        {
            return new MediaItem(displayUrl.GetString()!, MediaType.Image);
        }

        var thumbnailSrc = node.GetProperty("thumbnail_src").GetString()!;
        return new MediaItem(thumbnailSrc, MediaType.Image);
    }

    private static List<MediaItem> ExtractFromShortcodeMedia(JsonElement media)
    {
        var items = new List<MediaItem>();
        var typename = media.GetProperty("__typename").GetString();

        if (typename == "GraphSidecar")
        {
            var edges = media.GetProperty("edge_sidecar_to_children").GetProperty("edges");
            foreach (var edge in edges.EnumerateArray())
            {
                var node = edge.GetProperty("node");
                items.Add(ExtractSingleMedia(node));
            }
        }
        else
        {
            items.Add(ExtractSingleMedia(media));
        }

        return items;
    }

    private static MediaItem ExtractSingleMedia(JsonElement node)
    {
        var isVideo = node.GetProperty("is_video").GetBoolean();

        if (isVideo && node.TryGetProperty("video_url", out var videoUrl))
        {
            return new MediaItem(videoUrl.GetString()!, MediaType.Video);
        }

        var imageUrl = node.GetProperty("display_url").GetString()!;
        return new MediaItem(imageUrl, MediaType.Image);
    }

    private static List<MediaItem> ExtractFromApiItems(JsonElement apiItems)
    {
        var items = new List<MediaItem>();

        foreach (var item in apiItems.EnumerateArray())
        {
            if (item.TryGetProperty("carousel_media", out var carousel))
            {
                foreach (var carouselItem in carousel.EnumerateArray())
                {
                    items.Add(ExtractFromApiMediaItem(carouselItem));
                }
            }
            else
            {
                items.Add(ExtractFromApiMediaItem(item));
            }
        }

        return items;
    }

    private static MediaItem ExtractFromApiMediaItem(JsonElement item)
    {
        if (item.TryGetProperty("video_versions", out var videoVersions) &&
            videoVersions.GetArrayLength() > 0)
        {
            var bestVideo = videoVersions[0];
            return new MediaItem(bestVideo.GetProperty("url").GetString()!, MediaType.Video);
        }

        if (item.TryGetProperty("image_versions2", out var imageVersions) &&
            imageVersions.TryGetProperty("candidates", out var candidates) &&
            candidates.GetArrayLength() > 0)
        {
            var bestImage = candidates[0];
            return new MediaItem(bestImage.GetProperty("url").GetString()!, MediaType.Image);
        }

        return new MediaItem(string.Empty, MediaType.Image);
    }

    private static async Task<List<MediaItem>> TryHtmlMetaTags(string url)
    {
        var items = new List<MediaItem>();

        try
        {
            var html = await Http.GetStringAsync(url);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var videoMeta = doc.DocumentNode.SelectSingleNode("//meta[@property='og:video']");
            if (videoMeta != null)
            {
                var videoUrl = HttpUtility.HtmlDecode(videoMeta.GetAttributeValue("content", ""));
                if (!string.IsNullOrEmpty(videoUrl))
                {
                    items.Add(new MediaItem(videoUrl, MediaType.Video));
                    return items;
                }
            }

            var imageMeta = doc.DocumentNode.SelectSingleNode("//meta[@property='og:image']");
            if (imageMeta != null)
            {
                var imageUrl = HttpUtility.HtmlDecode(imageMeta.GetAttributeValue("content", ""));
                if (!string.IsNullOrEmpty(imageUrl))
                {
                    items.Add(new MediaItem(imageUrl, MediaType.Image));
                }
            }
        }
        catch
        {
            // Fall through
        }

        return items;
    }

    private static async Task<List<MediaItem>> TryEmbeddedJson(string url)
    {
        var items = new List<MediaItem>();

        try
        {
            var html = await Http.GetStringAsync(url);

            var pattern = SharedDataRegex();
            var match = pattern.Match(html);

            if (match.Success)
            {
                var json = match.Groups[1].Value;
                var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("entry_data", out var entryData) &&
                    entryData.TryGetProperty("PostPage", out var postPage) &&
                    postPage.GetArrayLength() > 0)
                {
                    var post = postPage[0];
                    if (post.TryGetProperty("graphql", out var graphql) &&
                        graphql.TryGetProperty("shortcode_media", out var media))
                    {
                        items = ExtractFromShortcodeMedia(media);
                    }
                }
            }

            if (items.Count == 0)
            {
                var altPattern = AdditionalDataRegex();
                foreach (Match altMatch in altPattern.Matches(html))
                {
                    try
                    {
                        var jsonStr = altMatch.Groups[1].Value;
                        var doc = JsonDocument.Parse(jsonStr);
                        var root = doc.RootElement;

                        if (root.TryGetProperty("shortcode_media", out var media))
                        {
                            items = ExtractFromShortcodeMedia(media);
                            if (items.Count > 0) break;
                        }
                    }
                    catch { }
                }
            }
        }
        catch
        {
            // Fall through
        }

        return items;
    }

    private static async Task DownloadFile(string mediaUrl, string filePath)
    {
        using var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

        using var response = await client.GetAsync(mediaUrl);
        response.EnsureSuccessStatusCode();
        await using var fileStream = File.Create(filePath);
        await response.Content.CopyToAsync(fileStream);
    }

    private static string NormalizeUrl(string url)
    {
        url = url.Trim();

        // If input is just a shortcode (no slashes or protocol), convert to full URL
        if (!url.Contains('/') && !url.Contains('.'))
        {
            url = $"https://www.instagram.com/p/{url}/";
        }

        var qIndex = url.IndexOf('?');
        if (qIndex > 0) url = url[..qIndex];
        if (!url.EndsWith('/')) url += '/';
        return url;
    }

    private static bool IsValidInstagramUrl(string url)
    {
        return InstagramUrlRegex().IsMatch(url);
    }

    private static string? ExtractShortcode(string url)
    {
        var match = ShortcodeRegex().Match(url);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.5");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Mode", "navigate");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "none");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "document");
        client.Timeout = TimeSpan.FromSeconds(60);

        return client;
    }

    [GeneratedRegex(@"https?://(www\.)?instagram\.com/(p|reel|reels|tv)/[\w-]+/?")]
    private static partial Regex InstagramUrlRegex();

    [GeneratedRegex(@"window\._sharedData\s*=\s*({.+?});")]
    private static partial Regex SharedDataRegex();

    [GeneratedRegex(@"<script[^>]*>window\.__additionalDataLoaded\([^,]*,\s*({.+?})\s*\)</script>")]
    private static partial Regex AdditionalDataRegex();

    [GeneratedRegex(@"instagram\.com/(?:p|reel|reels|tv)/([\w-]+)")]
    private static partial Regex ShortcodeRegex();

    [GeneratedRegex(@"csrftoken=([^;]+)")]
    private static partial Regex CsrfTokenRegex();
}

public record MediaItem(string Url, MediaType Type);

public enum MediaType
{
    Image,
    Video
}
