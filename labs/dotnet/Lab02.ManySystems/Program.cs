// Lab 02: Several systems, and an SDK that runs the loop for you.
//
// What it teaches
//   Lab 01 wrote the loop by hand. Here Microsoft.Extensions.AI runs it: tools are ordinary typed C# methods
//   (AIFunctionFactory.Create), and the function-invocation middleware asks the model, calls the methods, feeds
//   the results back and repeats. Your job shifts to what surrounds the loop: every call is wrapped so we can
//   record it (the timeline below). Five tools reach five different systems (FHIR EHR, a legacy lab system,
//   pharmacy, documents, knowledge), each answering in its own shape; adapters turn them into one envelope.
//   Still no policy gate: that is Lab 03.
//
// Mirrors the standalone app scenario 05 ("Three sources, one gap"): pharmacy answers with zero records, and
// the draft has to say so instead of guessing.
//
// Run (from the repository root)
//   dotnet run --project labs/dotnet/Lab02.ManySystems
//   dotnet run --project labs/dotnet/Lab02.ManySystems -- --yes --scripted
//   Common flags: --yes  --model <name>  --scripted  --question "<text>"  --no-pause  --list-models

using Labs.Common;
using Microsoft.Extensions.AI;

await using var lab = await LabRun.StartAsync(args, number: 2, title: "Several systems, SDK-managed loop");

var patient = lab.Ask("Patient", "demo-p001");
var question = lab.Ask("Question",
    $"Prepare a pre-visit summary for {patient}; include recent HbA1c, encounters and medication record availability.",
    lab.Settings.Question);

// ---- Tools are typed C# methods. AIFunctionFactory reads the signature and [Description] for the model. -----
var records = new RecordTools(lab.Systems);
AIFunction[] typed =
[
    AIFunctionFactory.Create(records.GetObservations,  RecordTools.Tool("get_observations")),
    AIFunctionFactory.Create(records.GetEncounters,    RecordTools.Tool("get_encounters")),
    AIFunctionFactory.Create(records.GetMedications,   RecordTools.Tool("get_medications")),
    AIFunctionFactory.Create(records.GetDocuments,     RecordTools.Tool("get_documents")),
    AIFunctionFactory.Create(records.SearchGuidelines, RecordTools.Tool("search_guidelines")),
];

// The runtime wraps each function (record, time, answer with the envelope) and adds the SDK's loop, 6 turns at most.
var session = Session.ForDemo(patient, "pre_visit_review", typed.Select(f => ToolCatalog.Find(f.Name)!));
var runtime = new ToolRuntime(lab.Systems, session, gate: null, lab.Model.Name);
IList<AITool> tools = runtime.Expose(typed);
IChatClient chat = runtime.Wrap(ModelClientFactory.CreateAIChatClient(lab.Settings, lab.Systems, lab.Model));

Ui.Step(1, "Question");
Ui.Block(Role.Plain, question);
Ui.Note($"{tools.Count} tools are offered. The SDK now loops: the model proposes, our wrappers run, the results go back.");

Ui.Step(2, "Call timeline, printed as each call happens");
List<ChatMessage> messages = [new(ChatRole.System, Prompts.RecordsAssistant), new(ChatRole.User, question)];
var callsFrom = lab.Systems.CallCount;
var response = await Ui.WorkingAsync($"Asking {lab.Model.Name} ...",
    () => chat.GetResponseAsync(messages, ToolRuntime.Options(tools)));
Ui.Note("Each → line is a call the model proposed; the blue lines are HTTP requests made by our code, not by the model.");
Ui.TimelineTable(runtime.Invocations);

Ui.Step(3, "Evidence returned to the model");
Ui.EvidenceTable(runtime.Invocations.SelectMany(i => i.Result.Evidence));
var empty = runtime.Invocations.Where(i => i.Result.Status != ToolStatus.Ok).Select(i => $"{i.Tool} ({i.Result.Status.Word()})").ToList();
if (empty.Count > 0) Ui.Line(Role.Warn, $"Not ok: {string.Join(", ", empty)}. Empty is not the same as normal.", "  ");

Ui.Step(4, "Draft for clinician review");
var draft = LabRun.CleanAnswer(response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text);
Ui.Panel($"Draft from {lab.Model.Name}", draft, Role.Model, "A draft, not a record: a clinician reviews it, and Lab 04 adds a verifier and an approval step.", markdown: true);

lab.Finish(runtime.ModelTurns, runtime.Invocations.Count, runtime.Tokens, callsFrom);
return 0;
