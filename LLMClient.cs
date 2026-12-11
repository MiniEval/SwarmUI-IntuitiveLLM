using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace IntuitiveLLM;

public class LLMUserSettings
{
    public string BaseUrl = "";
    public string ApiKey = "";
}

public record EnhanceOptions(string InstructTemplate, string Model, string PromptBody, int Width, int Height, string Ratio, 
    List<string> ImageDataUrls, int MaxTokens, long Seed, double Temperature, string reasoningEffort, bool UseCache);

public record EnhanceResult(string Text, bool FromCache, string CacheFile);

public record LLMModel(string Id, string Label);

/// <summary>Per-user settings, stored in Swarm's per-user generic data store. The key is never sent back to the browser.</summary>
public static class LLMSettingsStore
{
    public const string DataType = "intuitivellm", DataName = "settings";

    public static LLMUserSettings Load(User user)
    {
        string raw = user.GetGenericData(DataType, DataName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new();
        }
        try
        {
            JObject obj = JObject.Parse(raw);
            return new() { BaseUrl = obj.Value<string>("base_url") ?? "", ApiKey = obj.Value<string>("api_key") ?? "" };
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public static void Save(User user, LLMUserSettings settings)
    {
        JObject obj = new() { ["base_url"] = settings.BaseUrl, ["api_key"] = settings.ApiKey };
        user.SaveGenericData(DataType, DataName, obj.ToString(Formatting.None));
        LLMClient.ModelCache.Clear();
    }
}

/// <summary>Only the leading prompt section is enhanced; section tags such as &lt;refiner&gt; or &lt;segment:...&gt; are passed through untouched.</summary>
public static class PromptSplitter
{
    private static readonly Regex SectionTag = new(@"<(segment|object|refiner|video|extend)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingBase = new(@"^\s*<base>\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (string head, string body, string tail) Split(string prompt)
    {
        Match m = SectionTag.Match(prompt);
        int cut = m.Success ? m.Index : prompt.Length;
        string lead = prompt[..cut];
        string tail = prompt[cut..];
        Match b = LeadingBase.Match(lead);
        string head = b.Success ? b.Value : "";
        return (head, lead[head.Length..], tail);
    }
}

public static class LLMClient
{
    public const string PromptToken = "<PROMPT>";
    public const string WidthToken = "<WIDTH>";
    public const string HeightToken = "<HEIGHT>";
    public const string RatioToken = "<RATIO>";
    // public const int MaxCacheNameLength = 180;

    public static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    public static readonly ConcurrentDictionary<string, (DateTime At, List<LLMModel> Models)> ModelCache = new();

    // ---------- Instruct files ----------

    public static string LoadInstruct(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new SwarmReadableErrorException($"IntuitiveLLM: invalid instruct name '{name}'.");
        }
        string path = Path.Combine(IntuitiveLLMExtension.ConfigFolder, name + ".txt");
        if (!File.Exists(path))
        {
            throw new SwarmReadableErrorException($"IntuitiveLLM: instruct file '{name}.txt' not found in the Config folder.");
        }
        string text = File.ReadAllText(path);
        int count = 0, idx = 0;
        while ((idx = text.IndexOf(PromptToken, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += PromptToken.Length;
        }
        // Safeguard: 1 instance of <PROMPT> only
        if (count != 1)
        {
            throw new SwarmReadableErrorException($"IntuitiveLLM: instruct file '{name}.txt' must contain {PromptToken} exactly once (found {count}).");
        }
        return text;
    }

    // ---------- HTTP ----------

    public static string NormalizeBase(string url)
    {
        url = (url ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new SwarmReadableErrorException("IntuitiveLLM: set a valid API base URL (ending in /v1) under User Settings > IntuitiveLLM.");
        }
        return url;
    }

    private static void AddAuth(HttpRequestMessage req, string key)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    /// <summary>GET {base}/models. Label priority: name, display_name, id. Request ID priority: id, name, display_name.</summary>
    public static async Task<List<LLMModel>> ListModelsAsync(LLMUserSettings settings, CancellationToken ct = default)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, NormalizeBase(settings.BaseUrl) + "/models");
        AddAuth(req, settings.ApiKey);
        string body;
        try
        {
            using HttpResponseMessage resp = await Http.SendAsync(req, ct);
            body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new SwarmReadableErrorException($"IntuitiveLLM: model list failed with HTTP {(int)resp.StatusCode}: {Truncate(body, 300)}");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new SwarmReadableErrorException($"IntuitiveLLM: could not reach the LLM server: {ex.Message}");
        }
        JToken root = JToken.Parse(body);
        JArray arr = root as JArray ?? root["data"] as JArray ?? root["models"] as JArray ?? [];
        List<LLMModel> result = [];
        foreach (JToken item in arr)
        {
            LLMModel m = ParseModel(item);
            if (m is not null && !result.Any(r => r.Id == m.Id))
            {
                result.Add(m);
            }
        }
        return result;
    }

    private static string StrField(JObject obj, string field)
        => obj[field] is { Type: JTokenType.String } v && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString() : null;

    private static LLMModel ParseModel(JToken item)
    {
        if (item.Type == JTokenType.String)
        {
            return new(item.ToString(), item.ToString());
        }
        if (item is not JObject obj)
        {
            return null;
        }
        string name = StrField(obj, "name"), display = StrField(obj, "display_name"), id = StrField(obj, "id");
        string requestId = id ?? name ?? display; // what the chat endpoint actually accepts
        if (requestId is null)
        {
            return null;
        }
        return new(requestId, name ?? display ?? id); // what the user sees
    }

    public static List<LLMModel> GetModelObjects(User user)
    {
        if (user is null)
        {
            return [];
        }
        LLMUserSettings settings = LLMSettingsStore.Load(user);
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return [];
        }
        string cacheKey = user.UserID + "|" + settings.BaseUrl;
        if (ModelCache.TryGetValue(cacheKey, out var cached))
        {
            TimeSpan ttl = cached.Models.Count > 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5);
            if (DateTime.UtcNow - cached.At < ttl)
            {
                return cached.Models;
            }
        }
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            List<LLMModel> models = ListModelsAsync(settings, cts.Token).GetAwaiter().GetResult();
            ModelCache[cacheKey] = (DateTime.UtcNow, models);
            return models;
        }
        catch (Exception ex)
        {
            Logs.Debug($"IntuitiveLLM: model list failed: {ex.Message}");
            ModelCache[cacheKey] = (DateTime.UtcNow, []);
            return [];
        }
    }

    /// <summary>Dropdown entries in Swarm's "value///Display Name" format.</summary>
    public static List<string> GetModelsForSession(Session session)
        => GetModelObjects(session?.User).Select(m => m.Label == m.Id ? m.Id : $"{m.Id}///{m.Label}").ToList();

    /// <summary>Converts whatever is stored in the param (an ID, or an old label-only value) into the ID the API expects.</summary>
    public static string ResolveModelId(User user, string selected)
    {
        selected = selected.Trim();
        int sep = selected.IndexOf("///", StringComparison.Ordinal);
        if (sep >= 0)
        {
            selected = selected[..sep].Trim();
        }
        List<LLMModel> models = GetModelObjects(user);
        if (models.Any(m => m.Id == selected))
        {
            return selected;
        }
        return models.FirstOrDefault(m => m.Label == selected)?.Id ?? selected;
    }

    // ---------- Request building / caching ----------

    public static string ImageToDataUrl(Image img)
    {
        string b64 = img.AsBase64;
        string mime = b64.StartsWith("/9j/") ? "image/jpeg" : b64.StartsWith("UklGR") ? "image/webp" : "image/png";
        return $"data:{mime};base64,{b64}";
    }

    public static JObject BuildRequest(string model, string prompt, List<string> imageUrls, int maxTokens, long seed, double temperature, string reasoningEffort, string baseUrl = null)
    {
        JToken content;
        if (imageUrls is null || imageUrls.Count == 0)
        {
            content = prompt;
        }
        else
        {
            JArray parts = [new JObject { ["type"] = "text", ["text"] = prompt }];
            foreach (string url in imageUrls)
            {
                parts.Add(new JObject { ["type"] = "image_url", ["image_url"] = new JObject { ["url"] = url } });
            }
            content = parts;
        }
        // OpenAI operates on strict schemas and has deprecated max_tokens.
        bool isOpenAi = baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase);
        // Key order is fixed so the cache key is deterministic. The API key lives only in the HTTP header, never in this JSON.
        JObject req = new()
        {
            ["model"] = model,
            ["messages"] = new JArray { new JObject { ["role"] = "user", ["content"] = content } },
            [isOpenAi ? "max_completion_tokens" : "max_tokens"] = maxTokens,
            ["seed"] = seed,
            ["stream"] = false
        };
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
        {
            req["reasoning_effort"] = reasoningEffort;
        } 
        else 
        {
            req["temperature"] = Math.Round(temperature, 4);
        }
        return req;
    }

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Base64url of the request JSON.</summary>
    public static string CachePathFor(JObject request)
    {
        byte[] json = Encoding.UTF8.GetBytes(request.ToString(Formatting.None));
        string name = Base64Url(SHA256.HashData(json));
        return Path.Combine(IntuitiveLLMExtension.CacheFolder, name + ".txt");
    }

    public static async Task<EnhanceResult> EnhanceAsync(LLMUserSettings settings, EnhanceOptions o, CancellationToken ct = default)
    {
        string filled;
        filled = o.InstructTemplate.Replace(PromptToken, o.PromptBody, StringComparison.Ordinal);
        filled = filled.Replace(WidthToken, o.Width.ToString(), StringComparison.Ordinal);
        filled = filled.Replace(HeightToken, o.Height.ToString(), StringComparison.Ordinal);
        filled = filled.Replace(RatioToken, o.Ratio, StringComparison.Ordinal);
        JObject request = BuildRequest(o.Model, filled, o.ImageDataUrls, o.MaxTokens, o.Seed, o.Temperature, o.reasoningEffort, settings.BaseUrl);
        string cachePath = null;
        if (o.UseCache)
        {
            cachePath = CachePathFor(request);
            if (File.Exists(cachePath))
            {
                string cached = (await File.ReadAllTextAsync(cachePath, ct)).Trim();
                if (cached.Length > 0)
                {
                    return new(cached, true, cachePath);
                }
            }
        }
        string text = await ChatAsync(settings, request, ct);
        if (cachePath is not null)
        {
            Directory.CreateDirectory(IntuitiveLLMExtension.CacheFolder);
            string tmp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(tmp, text, ct);
            File.Move(tmp, cachePath, true);
        }
        return new(text, false, cachePath);
    }

    private static readonly Regex ThinkBlock = new(@"<(think|thinking)>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<string> ChatAsync(LLMUserSettings settings, JObject request, CancellationToken ct = default)
    {
        string url = NormalizeBase(settings.BaseUrl) + "/chat/completions";
        using HttpRequestMessage req = new(HttpMethod.Post, url)
        {
            Content = new StringContent(request.ToString(Formatting.None), Encoding.UTF8, "application/json")
        };
        AddAuth(req, settings.ApiKey);
        string body;
        try
        {
            using HttpResponseMessage resp = await Http.SendAsync(req, ct);
            body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new SwarmReadableErrorException($"IntuitiveLLM: chat request failed with HTTP {(int)resp.StatusCode}: {Truncate(body, 300)}");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new SwarmReadableErrorException($"IntuitiveLLM: could not reach the LLM server: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            throw new SwarmReadableErrorException("IntuitiveLLM: the chat request timed out.");
        }
        JToken content = (JObject.Parse(body)["choices"] as JArray)?.FirstOrDefault()?["message"]?["content"];
        string text = content switch
        {
            null => null,
            JArray parts => string.Join("", parts.Select(p => p["text"]?.ToString())),
            _ => content.ToString()
        };
        text = ThinkBlock.Replace(text ?? "", "").Trim();
        if (text.Length == 0)
        {
            throw new SwarmReadableErrorException("IntuitiveLLM: the LLM returned an empty response (try raising Max Tokens if the model is a reasoning model).");
        }
        return text;
    }
}