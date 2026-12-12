// Lab 01: First tool call, the loop written by hand.
//
// What it teaches
//   A language model never touches a system. It proposes a tool call as JSON; YOUR code runs it (with a key the
//   model never sees), puts the result back in the conversation, and asks again. This lab writes that loop out
//   in full with the official OpenAI client, one tool, no framework. There is no policy gate yet: that is Lab 03.
//
// Mirrors the standalone app scenario 01 ("Pre-visit briefing"): one typed, read-only retrieval and an answer
// that cites the source record.
//
// Run (from the repository root)
//   dotnet run --project labs/dotnet/Lab01.FirstToolCall                    pick a model, press Enter for defaults
//   dotnet run --project labs/dotnet/Lab01.FirstToolCall -- --yes --scripted   unattended, no language model
//   Common flags: --yes  --model <name>  --scripted  --question "<text>"  --no-pause  --list-models

using System.Text.Json;
using Labs.Common;
using OpenAI.Chat;

await using var lab = await LabRun.StartAsync(args, number: 1, title: "First tool call: the loop by hand");

var question = lab.Ask("Question", "What is the latest HbA1c recorded for demo-p001? Cite the record.", lab.Settings.Question);

// ---- The tool: a name, a description and a JSON schema. This is all the model is ever told. -----------------
var getObservations = ChatTool.CreateFunctionTool(
    functionName: "get_observations",
    functionDescription: ToolCatalog.ObservationsDescription,
    functionParameters: BinaryData.FromString("""
        { "type": "object",
          "properties": {
            "patient_id": { "type": "string", "pattern": "^demo-p[0-9]{3}$" },
            "code": { "type": "string", "enum": ["4548-4", "18262-6", "2160-0"], "description": "LOINC code from the allowlist." } },
          "required": ["patient_id", "code"], "additionalProperties": false }
        """));

var options = ModelClientFactory.CompletionOptions();          // temperature 0.1, at most 1500 output tokens
options.Tools.Add(getObservations);

var chat = ModelClientFactory.CreateChatClient(lab.Settings, lab.Systems, lab.Model);
List<ChatMessage> messages =
[
    ChatMessage.CreateSystemMessage(
        "You are a read-only records assistant working on synthetic data. Use the tool for every fact, " +
        "cite record ids in [square brackets] exactly as returned, and say plainly when nothing is returned."),
    ChatMessage.CreateUserMessage(question),
];

Ui.Step(1, "Question");
Ui.Block(Role.Plain, question);
Ui.Note("This text, the system prompt and the tool definition are everything the model sees.");

// ---- The loop: ask, run what was proposed, answer with the results, repeat. At most 6 model turns. ---------
int turns = 0, toolCalls = 0;
long tokens = 0;
string? answer = null;

while (turns < ToolRuntime.MaxTurns && answer is null)
{
    turns++;
    ChatCompletion completion = await Ui.WorkingAsync(
        $"Asking {lab.Model.Name} (turn {turns}) ...",
        async () => (await chat.CompleteChatAsync(messages, options)).Value);
    tokens += completion.Usage?.TotalTokenCount ?? 0;

    if (completion.ToolCalls.Count == 0)                       // no tool call: this is the final answer
    {
        answer = LabRun.CleanAnswer(completion.Content.FirstOrDefault()?.Text);
        break;
    }

    messages.Add(new AssistantChatMessage(completion));        // the assistant's turn must be replayed before its results

    foreach (ChatToolCall call in completion.ToolCalls)        // a model may ask for several tools in one turn
    {
        toolCalls++;
        Ui.Step(2, "The model proposed a tool call");
        Ui.Line(Role.Tool, call.FunctionName, "   ");
        Ui.Json(call.FunctionArguments.ToString());
        Ui.Note("The model only proposed this call. Your code decides whether to run it.");
        lab.Pause();

        Ui.Step(3, "The application made the HTTP call (the key stays here)");
        var before = lab.Systems.CallCount;
        ToolResult envelope = await RunToolAsync(call);
        foreach (var http in lab.Systems.CallsSince(before)) Ui.HttpLine(http);

        Ui.Step(4, "The envelope returned to the model");
        Ui.Json(envelope.ToJson());
        Ui.Note($"Status '{envelope.Status.Word()}': failures and empty results are data too, never exceptions.");

        messages.Add(ChatMessage.CreateToolMessage(call.Id, envelope.ToJson()));
    }
}

Ui.Step(5, "The answer");
if (answer is null) Ui.Line(Role.Warn, $"No final answer after {ToolRuntime.MaxTurns} model turns, so the loop stopped.", "   ");
else Ui.Panel($"Answer from {lab.Model.Name}", answer, Role.Model, "Check every value against the evidence ids above before relying on it.", markdown: true);

lab.Finish(turns, toolCalls, tokens);
return 0;

// ---- Running a proposed call. Lab 01 trusts the arguments' shape; Lab 03 puts a policy gate in front. --------
async Task<ToolResult> RunToolAsync(ChatToolCall call)
{
    if (call.FunctionName != "get_observations")
        return ToolResult.Blocked(call.FunctionName, "none", $"'{call.FunctionName}' is not a tool of this lab.");
    try
    {
        using var arguments = JsonDocument.Parse(call.FunctionArguments);
        var patient = arguments.RootElement.GetProperty("patient_id").GetString()!;
        var code = arguments.RootElement.GetProperty("code").GetString()!;
        return await Tools.GetObservationsAsync(lab.Systems, patient, code);
    }
    catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
    {
        return ToolResult.Failed("get_observations", "lis", "The arguments were not valid JSON with patient_id and code.");
    }
}
