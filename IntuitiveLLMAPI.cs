using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.WebAPI;

namespace IntuitiveLLM;

[API.APIClass("API routes for the IntuitiveLLM extension.")]
public static class IntuitiveLLMAPI
{
    public static void Register()
    {
        API.RegisterAPICall(IntuitiveLLMGetSettings, false, Permissions.EditUserSettings);
        API.RegisterAPICall(IntuitiveLLMSetSettings, true, Permissions.EditUserSettings);
        API.RegisterAPICall(IntuitiveLLMTestConnection, false, Permissions.EditUserSettings);
    }

    [API.APIDescription("Gets the current user's IntuitiveLLM settings. The API key is never returned.",
        "\"base_url\": \"http://localhost:1234/v1\", \"has_key\": true")]
    public static async Task<JObject> IntuitiveLLMGetSettings(Session session)
    {
        await Task.CompletedTask;
        LLMUserSettings s = LLMSettingsStore.Load(session.User);
        return new JObject { ["base_url"] = s.BaseUrl, ["has_key"] = !string.IsNullOrEmpty(s.ApiKey) };
    }

    [API.APIDescription("Saves IntuitiveLLM settings. Inputs: base_url, api_key (blank = keep existing), clear_key.",
        "\"success\": true")]
    public static async Task<JObject> IntuitiveLLMSetSettings(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        LLMUserSettings s = LLMSettingsStore.Load(session.User);
        if (rawInput.TryGetValue("base_url", out JToken baseUrl))
        {
            string url = baseUrl.ToString().Trim().TrimEnd('/');
            if (url.Length > 0)
            {
                LLMClient.NormalizeBase(url); // throws if not an absolute http(s) URL
            }
            s.BaseUrl = url;
        }
        if (rawInput.Value<bool?>("clear_key") == true)
        {
            s.ApiKey = "";
        }
        else if (rawInput.TryGetValue("api_key", out JToken key) && !string.IsNullOrWhiteSpace(key.ToString()))
        {
            s.ApiKey = key.ToString().Trim();
        }
        LLMSettingsStore.Save(session.User, s);
        return new JObject { ["success"] = true };
    }

    [API.APIDescription("Tests the saved connection by listing models.", "\"success\": true, \"models\": [\"model-a\"]")]
    public static async Task<JObject> IntuitiveLLMTestConnection(Session session)
    {
        LLMUserSettings s = LLMSettingsStore.Load(session.User);
        List<LLMModel> models = await LLMClient.ListModelsAsync(s);
        return new JObject { ["success"] = true, ["models"] = JArray.FromObject(models) };
    }
}