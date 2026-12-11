using System.IO;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace IntuitiveLLM;

public class IntuitiveLLMExtension : Extension
{
    public static string ConfigFolder, CacheFolder;

    public static T2IParamGroup LLMGroup;
    public static T2IRegisteredParam<string> InstructParam, ModelParam, ReasoningEffortParam;
    public static T2IRegisteredParam<bool> CacheParam, IncludeImageParam;
    public static T2IRegisteredParam<int> MaxTokensParam, SeedParam;
    public static T2IRegisteredParam<float> TemperatureParam;

    /// <summary>Remembers the user's original prompt so it can be restored after workflow generation.</summary>
    private static readonly ConditionalWeakTable<WorkflowGenerator, string> OriginalPrompts = new();

    public override void OnInit()
    {
        ConfigFolder = Path.GetFullPath(Path.Combine(FilePath, "Config"));
        CacheFolder = Path.GetFullPath(Path.Combine(FilePath, "Cache"));
        Directory.CreateDirectory(ConfigFolder);
        Directory.CreateDirectory(CacheFolder);

        ScriptFiles.Add("Assets/intuitivellm.js");
        IntuitiveLLMAPI.Register();
        RegisterParams();

        // Swap in the enhanced prompt before the positive/negative prompt steps run,
        // and restore the original once everything else has been built.
        WorkflowGenerator.AddStep(SwapInEnhancedPrompt, -100);
        WorkflowGenerator.AddStep(RestoreOriginalPrompt, 1_000_000_000);
        Logs.Init("IntuitiveLLM loaded.");
    }

    public static List<string> ListInstructs()
    {
        Directory.CreateDirectory(ConfigFolder);
        return Directory.EnumerateFiles(ConfigFolder, "*.txt")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void RegisterParams()
    {
        // The group header carries the enable/disable switch.
        LLMGroup = new("IntuitiveLLM Prompt Enhancer", Toggles: true, Open: false, IsAdvanced: false, OrderPriority: 9);

        InstructParam = T2IParamTypes.Register<string>(new("IntuitiveLLM Instruct",
            "Instruct file (.txt) from the extension's Config folder. It must contain <PROMPT> exactly once.",
            "Default", GetValues: _ => ListInstructs(), Type: T2IParamDataType.DROPDOWN, ValidateValues: false,
            Group: LLMGroup, OrderPriority: 1, FeatureFlag: "comfyui"));

        ModelParam = T2IParamTypes.Register<string>(new("IntuitiveLLM Model",
            "Model to use, as listed by the server's GET /models endpoint (uses 'name', then 'display_name', then 'id'). Set the server URL in User Settings.",
            "", GetValues: LLMClient.GetModelsForSession, Type: T2IParamDataType.DROPDOWN, ValidateValues: false,
            Group: LLMGroup, OrderPriority: 2, FeatureFlag: "comfyui"));

        CacheParam = T2IParamTypes.Register<bool>(new("IntuitiveLLM Cache",
            "If enabled, responses are saved in the extension's Cache folder and reused for identical requests.",
            "false", IgnoreIf: "false", Group: LLMGroup, OrderPriority: 3, FeatureFlag: "comfyui"));

        IncludeImageParam = T2IParamTypes.Register<bool>(new("IntuitiveLLM Include Image Prompt",
            "If enabled, the Prompt Images are sent to the LLM (base64 data URLs). Requires a vision-capable model.",
            "false", IgnoreIf: "false", Group: LLMGroup, OrderPriority: 4, FeatureFlag: "comfyui"));

        MaxTokensParam = T2IParamTypes.Register<int>(new("IntuitiveLLM Max Tokens",
            "Maximum tokens the LLM may generate. Default 4096 when not enabled.",
            "4096", Min: 1, Max: 1_000_000, Step: 1, Toggleable: true,
            Group: LLMGroup, OrderPriority: 5, FeatureFlag: "comfyui"));

        SeedParam = T2IParamTypes.Register<int>(new("IntuitiveLLM Seed",
            "LLM sampling seed. Default when not enabled: random if Cache is off, 0 if Cache is on.",
            "0", Min: 0, Max: int.MaxValue, Step: 1, Toggleable: true,
            Group: LLMGroup, OrderPriority: 6, FeatureFlag: "comfyui"));

        TemperatureParam = T2IParamTypes.Register<float>(new("IntuitiveLLM Temperature",
            "LLM sampling temperature. Default 1.0 when not enabled.",
            "1.0", Min: 0, Max: 5, Step: 0.05, ViewMax: 2, ViewType: ParamViewType.SLIDER, Toggleable: true,
            Group: LLMGroup, OrderPriority: 7, FeatureFlag: "comfyui"));
        
        ReasoningEffortParam = T2IParamTypes.Register<string>(new("IntuitiveLLM Reasoning Effort",
            "Reasoning effort level for thinking-capable models (e.g., none, minimal, low, medium, high). Leave disabled to use the model's default. Note: Unsupported on Anthropic API (use OpenRouter instead).",
            "medium", GetValues: _ => ["none", "minimal", "low", "medium", "high", "xhigh", "max"],
            Type: T2IParamDataType.DROPDOWN, ValidateValues: false, Toggleable: true,
            Group: LLMGroup, OrderPriority: 8, FeatureFlag: "comfyui"));
    }

    private static void SwapInEnhancedPrompt(WorkflowGenerator g)
    {
        T2IParamInput input = g.UserInput;
        if (!input.TryGet(InstructParam, out string instructName))
        {
            return; // Not enabled
        }
        string original = input.Get(T2IParamTypes.Prompt);
        if (string.IsNullOrWhiteSpace(original))
        {
            return;
        }
        (string head, string body, string tail) = PromptSplitter.Split(original);
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }
        var user = input.SourceSession?.User
            ?? throw new SwarmReadableErrorException("IntuitiveLLM: could not determine the requesting user.");
        if (!input.TryGet(ModelParam, out string model) || string.IsNullOrWhiteSpace(model))
        {
            throw new SwarmReadableErrorException("IntuitiveLLM: no model selected. Pick one in the IntuitiveLLM group (and set the server URL in User Settings).");
        }
        model = LLMClient.ResolveModelId(user, model);

        string template = LLMClient.LoadInstruct(instructName);
        int width = input.GetImageWidth();
        int height = input.GetImageHeight();
        string ratio = input.TryGet(T2IParamTypes.AspectRatio, out string aspectRatio) && !string.IsNullOrWhiteSpace(aspectRatio)
            ? aspectRatio
            : "Custom";
        bool cache = input.TryGet(CacheParam, out bool cacheVal) && cacheVal;
        int maxTokens = input.TryGet(MaxTokensParam, out int mt) ? mt : 4096;
        double temperature = input.TryGet(TemperatureParam, out float tf) ? tf : 1.0;
        long seed = input.TryGet(SeedParam, out int sd) ? sd : (cache ? 0 : Random.Shared.Next());
        bool includeImages = input.TryGet(IncludeImageParam, out bool inc) && inc;
        string reasoningEffort = input.TryGet(ReasoningEffortParam, out string re) && !string.IsNullOrWhiteSpace(re)
            ? re.Trim()
            : null;

        List<string> images = [];
        if (includeImages)
        {
            if (input.TryGet(T2IParamTypes.PromptImages, out List<Image> promptImages) && promptImages is not null)
            {
                images.AddRange(promptImages.Select(LLMClient.ImageToDataUrl));
            }
            if (images.Count == 0)
            {
                Logs.Warning("IntuitiveLLM: 'Include Image Prompt' is on but no Prompt Images were provided.");
            }
        }

        LLMUserSettings settings = LLMSettingsStore.Load(user);
        EnhanceResult result = LLMClient.EnhanceAsync(settings,
            new EnhanceOptions(template, model, body.Trim(), width, height, ratio, images, maxTokens, seed, temperature, reasoningEffort, cache)).GetAwaiter().GetResult();

        string enhanced = head + result.Text + (tail.Length > 0 ? " " + tail.TrimStart() : "");
        OriginalPrompts.AddOrUpdate(g, original);
        input.Set(T2IParamTypes.Prompt, enhanced);

        // Resolved values (including defaults and the actual random seed) -> image metadata.
        input.ExtraMeta["intuitivellm_instruct"] = instructName;
        input.ExtraMeta["intuitivellm_model"] = model;
        input.ExtraMeta["intuitivellm_cache"] = cache;
        input.ExtraMeta["intuitivellm_include_image_prompt"] = includeImages;
        input.ExtraMeta["intuitivellm_max_tokens"] = maxTokens;
        input.ExtraMeta["intuitivellm_seed"] = seed;
        input.ExtraMeta["intuitivellm_temperature"] = Math.Round(temperature, 4);
        input.ExtraMeta["intuitivellm_cache_hit"] = result.FromCache;
        input.ExtraMeta["intuitivellm_enhanced_prompt"] = enhanced;
        if (reasoningEffort is not null)
        {
            input.ExtraMeta["intuitivellm_reasoning_effort"] = reasoningEffort;
        }
    }

    private static void RestoreOriginalPrompt(WorkflowGenerator g)
    {
        if (OriginalPrompts.TryGetValue(g, out string original))
        {
            g.UserInput.Set(T2IParamTypes.Prompt, original);
            OriginalPrompts.Remove(g);
        }
    }
}