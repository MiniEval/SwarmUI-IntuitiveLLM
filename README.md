# SwarmUI-IntuitiveLLM
**IntuitiveLLM**: Easy-to-use LLM prompt enhancement extension for SwarmUI

## Features
- Simple and toggleable **LLM integration** for OpenAI API systems. Native support for OpenAI, Anthropic, and OpenRouter.
- Supports **image prompt inclusion** in LLM request.
- **Retains base prompt** in output media EXIF for SwarmUI.

## Setup
| Provider | v1 API URL | API Keys |
| :--- | :--- | :--- |
| OpenAI | `https://api.openai.com/v1` | [OpenAI API Keys](https://platform.openai.com/api-keys) |
| Anthropic | `https://api.anthropic.com/v1` | [Claude Platform API Keys](https://platform.claude.com/settings/keys) |
| OpenRouter | `https://openrouter.ai/api/v1` | [OpenRouter API Keys](https://openrouter.ai/settings/keys) |
1. Under **User** -> **User Settings**, set your desired v1 API and API key (if needed):  
![API setup](setup1.png)
2. (Optional) Create a .txt prompt structure and save it in `SwarmUI/src/Extensions/SwarmUI-IntuitiveLLM/Config/`. Ensure that there exists one `<PROMPT>` instance in the .txt, which will be replaced by the user-specified text-to-image prompt. A default `Default.txt` is provided for reference, and is usable with natural language image models. `<WIDTH> <HEIGHT> <RATIO>` are available for models requiring image dimensions/aspect ratio.
3. Enable the `Intuitive LLM Prompt Enhancer` in the Generate -> Inputs region:  
![Generate parameters](setup2.png)

## Limitations
- The prompt enhancement process is not included in the ComfyUI workflow for API key security reasons. Only the enhanced prompt is retained in the workflow.
- Only the base prompt is sent to the LLM. `<extend:...> <segment:...>` and other tags remain untouched.

MIT License
