using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Labs.Common;

/// <summary>
/// Builds the OpenAI client for the chosen model: the configured endpoint for a real model, or the scripted
/// stand-in at <c>&lt;FAKE_API_URL&gt;/v1</c> for <c>scripted-demo</c>. Everything after this call is identical
/// for both, which is the point: the lab code does not know which one it is talking to.
/// </summary>
public static class ModelClientFactory
{
    /// <summary>Request timeout for one model call (reasoning models can be slow).</summary>
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The official OpenAI chat client (lab 01 uses it directly).</summary>
    public static ChatClient CreateChatClient(LabSettings settings, FakeSystems systems, ModelChoice model)
    {
        Uri endpoint;
        string key;
        if (model.IsScripted)
        {
            endpoint = new Uri(systems.Url + "/v1");
            key = "not-needed";                                 // the scripted model accepts any Authorization header
        }
        else
        {
            var (configured, secret) = settings.Credentials;
            endpoint = configured ?? throw new InvalidOperationException("No model endpoint is configured. Use --scripted.");
            key = secret.Value;
        }

        var client = new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = endpoint, NetworkTimeout = NetworkTimeout });
        return client.GetChatClient(model.Name);
    }

    /// <summary>The same client seen through Microsoft.Extensions.AI's <see cref="IChatClient"/> (labs 02 to 04).</summary>
    public static IChatClient CreateAIChatClient(LabSettings settings, FakeSystems systems, ModelChoice model) =>
        CreateChatClient(settings, systems, model).AsIChatClient();

    /// <summary>The settings every lab uses for a model call (DESIGN.md section 6).</summary>
    public static ChatCompletionOptions CompletionOptions() => new() { Temperature = 0.1f, MaxOutputTokenCount = 1500 };
}
