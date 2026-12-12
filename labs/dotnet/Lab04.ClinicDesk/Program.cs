// Lab 04: Clinic desk, end to end.
//
// What it teaches
//   The whole path in one run, with every stage visible:
//     session -> policy -> retrieve -> normalize -> draft -> verify -> human review -> output and audit
//   The model drafts; code decides everything around it. Retrieval passes the policy gate. Adapters normalize
//   what the systems returned (a preliminary lab result that a final one replaced, a visit the billing feed
//   repeats). A verifier checks the draft against the evidence. A human approves, or not. The audit file records
//   every decision, so a reviewer can reconstruct what happened without the model's help.
//
// Scenarios (default first)
//   briefing        pre-visit briefing for demo-p001 (scenario 01 of the standalone app)
//   missing         LDL for demo-p001: no result exists, and the draft must say so (scenario 02)
//   outage          the laboratory system times out; the summary says laboratory values are missing (scenario 06)
//   messy           demo-p003: a superseded result and a possible duplicate visit, shown as flags
//   other-language  an outside clinic note in Tamil, rendered in English beside the original
//
// Run (from the repository root)
//   dotnet run --project labs/dotnet/Lab04.ClinicDesk
//   dotnet run --project labs/dotnet/Lab04.ClinicDesk -- --yes --scripted --scenario outage
//   Common flags: --yes  --model <name>  --scripted  --question "<text>"  --scenario <id>  --no-pause  --list-models

using Labs.Common;
using Microsoft.Extensions.AI;

await using var lab = await LabRun.StartAsync(args, number: 4, title: "Clinic desk, end to end");

Scenario[] scenarios =
[
    new("briefing", "demo-p001", "Summarize the recorded HbA1c history and latest visit for demo-p001. Show what evidence is missing. Cite the source records."),
    new("missing", "demo-p001", "For demo-p001, show the recorded LDL cholesterol results (LOINC 18262-6). If no result is present, say that clearly. Do not infer a value."),
    new("outage", "demo-p001", "Prepare a pre-visit summary for demo-p001; include recent HbA1c, encounters and medication record availability.", FaultOn: "lis"),
    new("messy", "demo-p003", "For demo-p003, show the latest creatinine result, the encounters and the medication orders. Flag anything uncertain. Cite the source records."),
    new("other-language", "demo-p003", "For demo-p003, show the outside clinic note, written in Tamil, rendered in English beside the original. Cite the source records."),
];
var chosen = Ui.Choose(lab.Settings, "Scenario", [.. scenarios.Select(s => s.Id)], "briefing", preset: lab.Settings.Scenario);
var scenario = scenarios.FirstOrDefault(s => s.Id == chosen) ?? throw new ArgumentException($"Unknown scenario '{chosen}'.");
var question = lab.Ask("Question", scenario.Question, lab.Settings.Question);

var pipeline = new Pipeline("session", "policy", "retrieve", "normalize", "draft", "verify", "human review", "output");
Ui.Blank();
pipeline.Show();
var callsFrom = lab.Systems.CallCount;

// ---- 1 session, 2 policy: trusted, built by code, before the model is involved at all. -----------------------
var session = Session.ForDemo(scenario.Patient, "pre_visit_review", ToolCatalog.All);
Ui.SessionTable(session);
pipeline.Done("session", $"clinician {session.Clinician}, patient {session.Patient}, purpose {session.Purpose}");
var gate = new PolicyGate(session, lab.Systems);
pipeline.Done("policy", $"{session.ExposedTools.Count} tools exposed, 7 checks before every call, budget {session.MaxCalls} calls");

// ---- 3 retrieve, 4 normalize, 5 draft: the model proposes, the gate decides, the SDK runs the loop. ---------
var runtime = new ToolRuntime(lab.Systems, session, gate, lab.Model.Name);
var records = new RecordTools(lab.Systems);
AIFunction[] typed =
[
    AIFunctionFactory.Create(records.GetObservations,  RecordTools.Tool("get_observations")),
    AIFunctionFactory.Create(records.GetEncounters,    RecordTools.Tool("get_encounters")),
    AIFunctionFactory.Create(records.GetMedications,   RecordTools.Tool("get_medications")),
    AIFunctionFactory.Create(records.GetDocuments,     RecordTools.Tool("get_documents")),
    AIFunctionFactory.Create(records.SearchGuidelines, RecordTools.Tool("search_guidelines")),
    AIFunctionFactory.Create(records.TranslateText,    RecordTools.Tool("translate_text")),
];
IList<AITool> tools = runtime.Expose(typed);
IChatClient chat = runtime.Wrap(ModelClientFactory.CreateAIChatClient(lab.Settings, lab.Systems, lab.Model));

ChatResponse response;
var retrieveClock = System.Diagnostics.Stopwatch.StartNew();
try
{
    if (scenario.FaultOn is { } system)
    {
        // The outage is real as far as the lab is concerned: the laboratory system will not answer within 4 s.
        await lab.Systems.Admin.SetFaultAsync(system, "timeout");
        Ui.Line(Role.Warn, $"Fault armed: the {system} system will time out until the lab clears it.", "  ");
    }
    Ui.Note("The model proposes tool calls; the gate decides each one; the SDK loops until the model answers.");
    response = await Ui.WorkingAsync($"retrieve: asking {lab.Model.Name} ...",
        () => chat.GetResponseAsync([new(ChatRole.System, Prompts.RecordsAssistant), new(ChatRole.User, question)], ToolRuntime.Options(tools)));
}
finally
{
    // Faults never outlive the run, even when the run fails.
    if (scenario.FaultOn is not null) await lab.Systems.Admin.ClearFaultsAsync();
}

var calls = runtime.Invocations;
var results = calls.Select(c => c.Result).ToList();
var evidence = results.SelectMany(r => r.Evidence).ToList();
var refused = calls.Count(c => !c.Gate.Allowed);
pipeline.Done("retrieve", $"{calls.Count} tool call(s), {refused} refused, {calls.SelectMany(c => c.Http).Where(h => h.Status is >= 200 and < 300).Select(h => h.System).Distinct().Count()} system(s) answered, " +
                          $"{string.Join(", ", calls.Select(c => $"{c.Tool}:{c.Result.Status.Word()}"))}");

var flagged = evidence.Where(e => e.Flags.Count > 0).ToList();
pipeline.Done("normalize", $"{evidence.Count} evidence item(s) in one envelope shape, {flagged.Count} flagged" +
                           (flagged.Count > 0 ? $" ({string.Join(", ", flagged.SelectMany(e => e.Flags).Distinct())})" : ""));

var draft = LabRun.CleanAnswer(response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text);
pipeline.Done("draft", $"{lab.Model.Name} wrote {draft.Length} characters in {runtime.ModelTurns} model turn(s)");

Ui.Heading("Evidence the draft may cite");
Ui.EvidenceTable(evidence);
foreach (var call in calls.Where(c => c.Result.Status is ToolStatus.Error or ToolStatus.Denied or ToolStatus.Blocked))
    Ui.Line(Role.Fail, $"{call.Tool}: {call.Result.Status.Word()}. {call.Result.Message}", "  ");

IReadOnlyList<CheckRow> translationCheck = [];
if (scenario.Id == "other-language")
{
    var translation = results.FirstOrDefault(r => r.Tool == "translate_text" && r.Status == ToolStatus.Ok);
    if (translation is null) Ui.Line(Role.Warn, "The model did not obtain a translation, so there is nothing to show side by side.", "  ");
    else
    {
        var pairs = Tools.TranslationPairs(translation.Evidence);
        Ui.Heading("Original beside English (a reading aid, not a replacement)");
        Ui.SideBySide(pairs, "ta");
        Ui.Note("Tamil is only the example. The pattern is the same for any language pair.");
        translationCheck = Verifier.CheckTranslation(pairs);
        Ui.Heading("Numbers, dates and units of the original, looked for in the English");
        Ui.CheckTable(translationCheck, "in the original");
    }
}

// ---- 6 verify: plain code compares the draft with the evidence. ------------------------------------------------
var verification = Verifier.Verify(draft, results);
var verified = verification.All(r => r.Pass);
Ui.Heading("Verifier");
Ui.CheckTable(verification);
pipeline.Done("verify", verified ? "all 4 checks passed" : $"{verification.Count(r => !r.Pass)} of 4 checks failed");

// ---- 7 human review: nothing is released without a person (or an explicit unattended-run label). -----------------
string status, review;
if (!verified) { status = "FAILED VERIFICATION"; review = "not requested: verification failed"; pipeline.Skipped("human review", "not asked, because verification failed"); }
else
{
    var approved = Ui.Confirm(lab.Settings, "Approve this draft?");
    var automatic = !lab.Settings.CanPrompt;
    status = approved ? "APPROVED" : "REJECTED";
    review = approved ? (automatic ? "auto-approved for the unattended run" : "approved by the reviewer") : "rejected by the reviewer";
    pipeline.Done("human review", review);
}

// ---- 8 output and audit ---------------------------------------------------------------------------------------
Ui.Panel($"Draft: {status}", draft, status == "APPROVED" ? Role.Ok : Role.Fail,
    status == "APPROVED" ? $"Released ({review}). It is still a draft for a clinician, not a record." : "Not released. " + (verified ? "The reviewer rejected it." : "The verifier failures above say why."), markdown: true);

var allHttp = lab.Systems.CallsSince(callsFrom);
var file = AuditFile.Write(lab.Settings, "lab04", scenario.Id, new
{
    lab = "lab04-clinic-desk",
    scenario = scenario.Id,
    time = DateTimeOffset.Now,
    model = new { name = lab.Model.Name, kind = lab.Model.IsScripted ? "scripted" : "real", endpoint = lab.Model.IsScripted ? "fake systems (scripted model)" : lab.Settings.EndpointLabel },
    session,
    question,
    gate_decisions = runtime.Trail.ToAuditRecords(),
    http_calls = allHttp.Select(h => new { h.System, h.Method, url = h.Url, h.Status, h.Ms }),
    evidence_ids = evidence.Select(e => e.Id),
    verifier = verification,
    translation_check = translationCheck,
    review = new { decision = status, how = review },
    draft,
});
pipeline.Done("output", $"audit file {AuditFile.Display(file)}");

if (scenario.FaultOn is not null)
{
    var left = await lab.Systems.Admin.GetFaultsAsync();
    Ui.Line(left.Count == 0 ? Role.Ok : Role.Fail, left.Count == 0 ? "Fault cleared: GET /admin/faults returns an empty list." : $"{left.Count} fault(s) still armed!", "  ");
}

lab.Finish(runtime.ModelTurns, calls.Count, runtime.Tokens, callsFrom);
return 0;

internal sealed record Scenario(string Id, string Patient, string Question, string? FaultOn = null);
