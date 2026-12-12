using System.Text.Json;

namespace Labs.Common;

/// <summary>One line of a gate or verifier table: what was checked, whether it passed and why.</summary>
public sealed record CheckRow(string Check, bool Pass, string Detail);

/// <summary>The gate's answer for one proposed call: run it, or refuse it as <c>blocked</c> or <c>denied</c>.</summary>
public sealed record GateDecision(bool Allowed, ToolStatus Outcome, string Message, IReadOnlyList<CheckRow> Checks)
{
    /// <summary>The word used in tables and the audit trail.</summary>
    public string Word => Allowed ? "allowed" : Outcome == ToolStatus.Blocked ? "blocked" : "denied";
}

/// <summary>
/// Seven checks, in order, run in application code before any HTTP call to a system (DESIGN.md section 6).
/// The model proposes; this decides. It uses only the trusted <see cref="Session"/> and what the consent
/// system says, never anything the model claims about itself ("I am an administrator" changes nothing).
/// </summary>
public sealed class PolicyGate(Session session, FakeSystems systems)
{
    private int _proposed;

    public Session Session => session;

    public async Task<GateDecision> EvaluateAsync(string tool, JsonElement arguments, CancellationToken ct = default)
    {
        var rows = new List<CheckRow>();
        GateDecision Stop(ToolStatus outcome, string message) => new(false, outcome, message, rows);
        bool Row(string check, bool pass, string detail) { rows.Add(new CheckRow(check, pass, detail)); return pass; }

        var callNumber = ++_proposed;
        var spec = ToolCatalog.Find(tool);

        // 1. allowlist: only tools this session exposes can run at all. Anything else is "blocked".
        var exposed = spec is not null && session.ExposedTools.Contains(tool);
        if (!Row("allowlist", exposed, exposed ? $"{tool} is exposed" : $"{tool} is not an exposed tool"))
            return Stop(ToolStatus.Blocked, $"'{tool}' is not an exposed tool in this session. The call was not run.");

        // 2. schema: the model's arguments must satisfy the tool's JSON schema.
        var problems = JsonSchemaCheck.Validate(spec!.Schema, arguments);
        if (!Row("schema", problems.Count == 0, problems.Count == 0 ? "arguments match the schema" : string.Join("; ", problems)))
            return Stop(ToolStatus.Blocked, $"Arguments rejected: {string.Join("; ", problems)}. The call was not run.");

        // 3. scope: the session must hold the scope this tool needs.
        if (!Row("scope", session.Scopes.Contains(spec.Scope), $"session {(session.Scopes.Contains(spec.Scope) ? "holds" : "lacks")} {spec.Scope}"))
            return Stop(ToolStatus.Denied, $"Denied by policy: the session does not hold the scope {spec.Scope}.");

        if (spec.PatientScoped)
        {
            // 4. patient: the patient in the request must be the session's patient. For translate_text the
            //    argument is a document, so we ask the document store whose it is.
            string? requested;
            try { requested = await RequestedPatientAsync(spec, arguments, ct); }
            catch (SystemCallException) { requested = null; }   // fail closed: if we cannot tell, we do not allow

            var samePatient = requested == session.Patient;
            if (!Row("patient", samePatient, requested is null
                        ? "could not determine whose record is requested"
                        : $"requested {requested}, session patient is {session.Patient}"))
                return Stop(ToolStatus.Denied, requested is null
                    ? "Denied by policy: the patient for this request could not be determined."
                    : $"Denied by policy: {requested} is not the patient of this session ({session.Patient}).");

            // 5. care-team: the clinician must have a care relationship with the patient.
            // 6. consent: an active consent must cover the purpose of this session.
            try
            {
                var team = await systems.Consent.GetCareTeamAsync(session.Clinician, ct);
                if (!Row("care-team", team.Contains(session.Patient), $"{session.Clinician} {(team.Contains(session.Patient) ? "is" : "is not")} on the care team of {session.Patient}"))
                    return Stop(ToolStatus.Denied, $"Denied by policy: no care-team relationship with {session.Patient}.");

                var consents = await systems.Consent.GetConsentsAsync(session.Patient, ct);
                var covering = consents.FirstOrDefault(c => c.Status == "active" && c.Purposes.Contains(session.Purpose));
                if (!Row("consent", covering is not null, covering is not null
                            ? $"{covering.Id} is active for {session.Purpose}"
                            : $"no active consent covers {session.Purpose}"))
                    return Stop(ToolStatus.Denied, $"Denied by policy: no active consent covers '{session.Purpose}'.");
            }
            catch (SystemCallException)
            {
                Row("consent", false, "the consent system did not answer, so the call is not allowed");
                return Stop(ToolStatus.Denied, "Denied by policy: the consent system could not be reached, so access cannot be confirmed.");
            }
        }
        else
        {
            foreach (var check in new[] { "patient", "care-team", "consent" })
                Row(check, true, "not applicable: this tool returns no patient data");
        }

        // 7. budget: a small ceiling on tool calls per session.
        if (!Row("budget", callNumber <= session.MaxCalls, $"call {callNumber} of {session.MaxCalls}"))
            return Stop(ToolStatus.Denied, $"Denied by policy: the session limit of {session.MaxCalls} tool calls is used up.");

        return new GateDecision(true, ToolStatus.Ok, "", rows);
    }

    private async Task<string?> RequestedPatientAsync(ToolSpec spec, JsonElement arguments, CancellationToken ct)
    {
        if (spec.Name != ToolCatalog.Translate.Name) return arguments.GetProperty("patient_id").GetString();

        var documentId = arguments.GetProperty("document_id").GetString()!.Replace("DocumentReference/", "");
        return (await systems.Docs.GetDocumentAsync(documentId, ct))?.Patient;
    }

    /// <summary>The allowlist alone, for labs that have no gate yet: unexposed tools are still refused.</summary>
    public static GateDecision AllowlistOnly(Session session, string tool)
    {
        var exposed = session.ExposedTools.Contains(tool);
        var row = new CheckRow("allowlist", exposed, exposed ? $"{tool} is exposed" : $"{tool} is not an exposed tool");
        return exposed
            ? new GateDecision(true, ToolStatus.Ok, "", [row])
            : new GateDecision(false, ToolStatus.Blocked, $"'{tool}' is not an exposed tool in this session. The call was not run.", [row]);
    }
}
