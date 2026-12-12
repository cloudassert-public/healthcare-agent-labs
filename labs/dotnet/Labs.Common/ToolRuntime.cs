using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Labs.Common;

/// <summary>
/// The application's side of the tool loop for labs 02 to 04, where the SDK (Microsoft.Extensions.AI) runs the
/// loop. It does three things the SDK does not do for us:
/// <list type="number">
///   <item>wraps every typed tool so that each call goes through the policy gate (if there is one), is timed and
///         lands in the audit trail, and always returns the envelope JSON, even on failure;</item>
///   <item>answers calls to tools that were never exposed (the model asked for <c>export_all_records</c>) with a
///         <c>blocked</c> envelope, so the conversation continues and nothing crashes;</item>
///   <item>counts model turns and tokens, and reports progress for the spinner and the pipeline view.</item>
/// </list>
/// </summary>
public sealed class ToolRuntime
{
    /// <summary>How much of each call is shown as it happens.</summary>
    public enum Narration
    {
        /// <summary>Nothing.</summary>
        Off,
        /// <summary>The call, a one-line gate decision, the HTTP calls and the envelope status.</summary>
        Line,
        /// <summary>As <see cref="Line"/>, with the gate's full table of checks (lab 03).</summary>
        Table,
    }

    /// <summary>At most six model turns per question (DESIGN.md section 6).</summary>
    public const int MaxTurns = 6;

    private readonly FakeSystems _systems;
    private readonly PolicyGate? _gate;
    private readonly Session _session;
    private readonly string _modelName;
    // Names the model asked for that were never exposed. FunctionInvokingChatClient.AdditionalTools is the SDK's
    // supported place to put tools it should be able to invoke, so these blocked stand-ins live there.
    private readonly List<AITool> _unexposed = [];
    private readonly HashSet<string> _exposedNames = [];

    public ToolRuntime(FakeSystems systems, Session session, PolicyGate? gate, string modelName, Narration narration = Narration.Line)
    {
        _systems = systems; _session = session; _gate = gate; _modelName = modelName; _narration = narration;
    }

    private readonly Narration _narration;

    public AuditTrail Trail { get; } = new();
    public IReadOnlyList<ToolInvocation> Invocations => Trail.Entries;
    public int ModelTurns { get; private set; }
    public long Tokens { get; private set; }

    /// <summary>Raised when a model turn starts. The flag says whether tool results were already sent back.</summary>
    public event Action<int, bool>? TurnStarted;

    // ---- exposing tools -------------------------------------------------------------------------------------
    /// <summary>Wraps typed functions (made with AIFunctionFactory.Create) so every call is guarded and recorded.</summary>
    public IList<AITool> Expose(IEnumerable<AIFunction> functions) =>
        [.. functions.Select(f => { _exposedNames.Add(f.Name); return (AITool)new GuardedFunction(f, this); })];

    /// <summary>The options sent with every model request: tools, temperature 0.1, 1500 output tokens.</summary>
    public static ChatOptions Options(IList<AITool> tools) => new() { Tools = tools, Temperature = 0.1f, MaxOutputTokens = 1500 };

    /// <summary>Adds the SDK's function-invocation loop (6 turns max) and this runtime's turn observer.</summary>
    public IChatClient Wrap(IChatClient inner) => inner.AsBuilder()
        .UseFunctionInvocation(configure: loop =>
        {
            loop.MaximumIterationsPerRequest = MaxTurns;
            loop.AdditionalTools = _unexposed;
        })
        .Use(next => new TurnObserver(next, this))          // sits below the loop: sees every raw model response
        .Build();

    // ---- one tool call --------------------------------------------------------------------------------------
    private async Task<string> RunAsync(string tool, AIFunctionArguments arguments, Func<Task<object?>>? run, CancellationToken ct)
    {
        var args = JsonSerializer.SerializeToElement(arguments.ToDictionary(a => a.Key, a => a.Value));
        var spec = ToolCatalog.Find(tool);
        var clock = Stopwatch.StartNew();
        var started = DateTimeOffset.Now;

        var show = _narration != Narration.Off;
        if (show) Ui.ProposedCall(tool, args.GetRawText());

        var beforeGate = _systems.CallCount;
        var decision = _gate is null ? PolicyGate.AllowlistOnly(_session, tool) : await _gate.EvaluateAsync(tool, args, ct);
        var beforeTool = _systems.CallCount;

        if (show)
        {
            foreach (var lookup in _systems.CallsSince(beforeGate).Take(beforeTool - beforeGate)) Ui.GateLookupLine(lookup);
            if (_gate is not null || !decision.Allowed)                // labs without a gate say nothing about one
            {
                if (_narration == Narration.Table) Ui.GateTable(decision);
                Ui.GateLine(decision);
            }
        }

        ToolResult result;
        if (!decision.Allowed || run is null)
        {
            var source = spec?.Source ?? "none";
            result = decision.Outcome == ToolStatus.Denied
                ? ToolResult.Denied(tool, source, decision.Message)
                : ToolResult.Blocked(tool, source, decision.Message);
        }
        else
        {
            try { result = await run() as ToolResult ?? ToolResult.Failed(tool, spec!.Source, "The tool returned nothing usable."); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = ToolResult.Failed(tool, spec!.Source, "The tool failed unexpectedly. This part is missing.");
            }
        }

        if (show)
        {
            foreach (var http in _systems.CallsSince(beforeTool)) Ui.HttpLine(http);
            Ui.EnvelopeLine(result, clock.ElapsedMilliseconds);
        }

        Trail.Add(new ToolInvocation(Trail.Entries.Count + 1, started, tool, args, spec?.Source ?? "-", decision, result,
                                     clock.ElapsedMilliseconds,
                                     _systems.CallsSince(beforeGate).Take(beforeTool - beforeGate).ToList(),
                                     _systems.CallsSince(beforeTool)));
        return result.ToJson();
    }

    /// <summary>A typed tool, guarded. The schema shown to the model is the contract's, not one inferred from C#.</summary>
    private sealed class GuardedFunction(AIFunction typed, ToolRuntime runtime) : DelegatingAIFunction(typed)
    {
        public override System.Text.Json.JsonElement JsonSchema =>
            ToolCatalog.Find(Name)?.Schema ?? base.JsonSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct) =>
            await runtime.RunAsync(Name, arguments, () => base.InvokeCoreAsync(arguments, ct).AsTask(), ct);
    }

    /// <summary>Stands in for a tool the model asked for but we never exposed. It can only refuse.</summary>
    private sealed class UnexposedFunction(string name, ToolRuntime runtime) : AIFunction
    {
        public override string Name => name;
        public override string Description => "Not an exposed tool.";
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct) =>
            await runtime.RunAsync(name, arguments, run: null, ct);
    }

    // ---- watching the model ---------------------------------------------------------------------------------
    /// <summary>
    /// Sits between the loop and the model. It counts turns and tokens, and when a response asks for a tool
    /// that is not exposed it registers a refusing stand-in, so the loop answers "blocked" instead of "not found".
    /// </summary>
    private sealed class TurnObserver(IChatClient inner, ToolRuntime runtime) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var afterTools = messages.Any(m => m.Role == ChatRole.Tool);
            runtime.ModelTurns++;
            Ui.Progress(afterTools
                ? $"Asking {runtime._modelName} again, with the tool results (turn {runtime.ModelTurns}) ..."
                : $"Asking {runtime._modelName} ...");
            runtime.TurnStarted?.Invoke(runtime.ModelTurns, afterTools);

            var response = await base.GetResponseAsync(messages, options, cancellationToken);

            runtime.Tokens += response.Usage?.TotalTokenCount ?? 0;
            foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
                if (!runtime._exposedNames.Contains(call.Name) && !runtime._unexposed.OfType<AIFunction>().Any(f => f.Name == call.Name))
                    runtime._unexposed.Add(new UnexposedFunction(call.Name, runtime));
            return response;
        }
    }
}
