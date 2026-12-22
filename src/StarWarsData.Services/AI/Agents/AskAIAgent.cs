using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents.CharacterTimelines;
using StarWarsData.Services.AI.Guardrails;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services.AI.Agents;

/// <summary>
/// The streaming chat agent served at <c>/kernel/stream</c> via the AGUI protocol.
/// Owns the construction of the <see cref="AIAgent"/> instance: chat client wiring,
/// toolkit registration (Component, DataExplorer, GraphRAG, KGAnalytics, wiki search;
/// the Mongo MCP read tools only when enabled and guarded — ADR-014), pre/post hooks and
/// output guardrails (ADR-014), tool-call budget, topic guardrail, the core prompt
/// (<see cref="AgentPrompts"/>) and its playbooks (<see cref="AgentPlaybooks"/>).
///
/// Resolved as a DI singleton in <see cref="StarWarsData.ApiService"/> Program.cs;
/// <c>AddSingleton&lt;AIAgent&gt;(sp =&gt; sp.GetRequiredService&lt;AskAIAgent&gt;().Build())</c>
/// hands the constructed agent to <c>MapAGUIServer</c>.
/// </summary>
public sealed class AskAIAgent(
    IOptions<SettingsOptions> settingsOptions,
    IOptions<JsonOptions> jsonOptions,
    OpenAIClient openAiClient,
    IMongoClient mongoClient,
    ByokChatClient byokClient,
    GraphRAGToolkit graphRAG,
    KnowledgeGraphQueryService kgService,
    OpenAiStatusService aiStatus,
    ILoggerFactory loggerFactory,
    IHttpContextAccessor httpContextAccessor,
    IServiceScopeFactory scopeFactory,
    [FromKeyedServices("mongodb-mcp")] McpClient? mcpClient = null,
    KgOntologyProvider? ontologyProvider = null
)
{
    /// <summary>Model round trips the tool loop allows per turn (<c>MaximumIterationsPerRequest</c>), shared with the tool-call budget.</summary>
    const int MaxToolLoopIterations = 12;

    public AIAgent Build()
    {
        var settings = settingsOptions.Value;
        // Pass the same serializer options AGUI hosting uses to every AIFunctionFactory.Create
        // call. Without this, M.E.AI's argument deserializer falls back to a default
        // JsonSerializerOptions that doesn't share a type-info chain with AGUI hosting —
        // tools with complex parameter types (List<int>, List<Reference>, our descriptor
        // POCOs) fail argument binding, M.E.AI substitutes 'Error: Function failed.' as
        // the result, AGUI hosting writes that raw string to the wire, and AGUIChatClient
        // chokes parsing it as JsonElement. Documented in the official AG-UI backend tool
        // rendering tutorial — non-negotiable when tool params aren't primitives.
        var serializerOptions = jsonOptions.Value.SerializerOptions;

        // Spec 046 FR-3: every toolkit defaults its continuity filter from the request-scoped
        // site filter (ADR-008) through the same IToolFilterContext, not just GraphRAG.
        var filterContext = new HttpToolFilterContext(httpContextAccessor);
        var componentToolkit = new ComponentToolkit(filterContext);
        var dataExplorer = new DataExplorerToolkit(mongoClient, settingsOptions, filterContext);

        // Wiki text search — registered directly as a tool so the model sees it
        // (UseAIContextProviders does not reliably surface tools via AGUI streaming)
        var pagesCollection = mongoClient.GetDatabase(settings.DatabaseName).GetCollection<BsonDocument>(Collections.Pages);
        var wikiSearchProvider = new StarWarsWikiSearchProvider(pagesCollection, loggerFactory);

        var kgAnalytics = new KGAnalyticsToolkit(kgService, mongoClient, settings.DatabaseName, filterContext, includeTimelineCategories: true);

        // Spec 046 FR-5: the Ask tool surface is assembled in one place,
        // AgentToolCatalog.BuildAskTools, so the unit tests measure exactly what ships.
        var characterTimelines = new CharacterTimelineToolkit(ReadTimelineAsync, filterContext);
        var tools = AgentToolCatalog.BuildAskTools(graphRAG, kgAnalytics, characterTimelines, dataExplorer, componentToolkit, wikiSearchProvider, serializerOptions, filterContext);
        // Spec 046 FR-2: off unless Settings.AgentMongoReadToolsEnabled, and then only through the
        // collection-allowlist guard (database injected server-side). See ADR-014.
        AgentToolCatalog.AddMcpReadTools(tools, mcpClient, settings, loggerFactory.CreateLogger("AgentMongoReadTools"));

        // Spec 046 FR-6: short core prompt + per-intent playbooks. Skills mode advertises the
        // playbooks by name and the model loads the one it needs (load_skill); Inline mode puts
        // them all in the prompt; Off sends the core prompt alone.
        var playbookMode = AgentPlaybooks.ParseMode(settings.AskPlaybookMode, AgentPlaybookMode.Inline);
        var instructions = AgentPrompts.Build(AgentPlaybooks.Ask, playbookMode);

        // Spec 048 research prototype (off by default): the generated KG ontology as a schema card
        // in the prompt and/or the follow_path tool. Not part of the ADR-013 tool budget.
        var ontologyMode = KgOntologyProvider.ParseMode(settings.AgentOntologyMode);
        if (ontologyMode != AgentOntologyMode.Off && ontologyProvider is not null)
        {
            var ontology = ontologyProvider.GetAsync().GetAwaiter().GetResult();
            if (ontologyMode.HasFlag(AgentOntologyMode.Card))
                instructions = instructions + "\n\n" + OntologyCard.Render(ontology);
            if (ontologyMode.HasFlag(AgentOntologyMode.Paths))
                tools.InsertRange(
                    tools.FindIndex(t => t.Name == ToolNames.GraphRAG.GetRelationships) + 1,
                    new OntologyToolkit(ontologyProvider, mongoClient, settings.DatabaseName, filterContext).AsAIFunctions(serializerOptions)
                );
        }
        var skills = playbookMode == AgentPlaybookMode.Skills ? AgentPlaybooks.CreateSkillsProvider(AgentPlaybooks.Ask, loggerFactory) : null;

        // Explicit function-invocation wiring with a hard iteration cap. Default is 40, which
        // is far too generous for this app — see specs/012-ai-agent-tool-call-efficiency/spec.md.
        // We also opt out of the agent's auto-wrapping (UseProvidedChatClientAsIs = true) so the
        // settings configured here are the ones that actually run.
        // Spec 046 FR-1 / ADR-014: one policy object shared by the chat-client guardrail and the agent hooks.
        var guardrails = AgentGuardrailOptions.Ask;
        var guardrailsLogger = loggerFactory.CreateLogger("AgentGuardrails");

        var chatClient = new ChatClientBuilder(byokClient)
            // Hide the skill tools no playbook uses (resources / scripts) before the tool loop sees them.
            .UseAgentPlaybookTools()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = MaxToolLoopIterations;
                c.AllowConcurrentInvocation = true;
            })
            // Spec 046 FR-1 / ADR-014: output guardrail directly below the tool loop, so it sees each model
            // iteration — scrubs leaked tool-call syntax (one bounded retry), verifies links
            // against this turn's tool results, and makes one corrective follow-up when a render was expected.
            .UseOutputGuardrails(guardrails, guardrailsLogger)
            // Per-request reasoning effort (ADR-012): Settings.AskReasoningEffort by default, raised by a
            // "Think harder" [EFFORT: x] tag only for authenticated/BYOK requests, clamped to
            // Settings.MaxRequestReasoningEffort. Inside FIC so every tool-loop iteration gets it.
            .Use(inner => new ReasoningEffortChatClient(inner, settings.AskReasoningEffort, httpContextAccessor, settings.MaxRequestReasoningEffort))
            // Explicit service tier (ADR-012 amendment): Standard, not the project default (Priority).
            .Use(inner => new ServiceTierChatClient(inner, settings.OpenAiServiceTier))
            .UseOpenTelemetry(configure: t => t.EnableSensitiveData = false)
            .Build();

        // Lightweight classifier client for topic guardrail (always uses server key)
        var classifierClient = AgentToolCatalog.CreateClassifier(openAiClient, settings);

        var guardrailLogger = loggerFactory.CreateLogger("StarWarsTopicGuardrail");
        var budgetLogger = loggerFactory.CreateLogger("ToolCallBudget");

        var agentOptions = new ChatClientAgentOptions
        {
            // AGUI hosting 1.29 requires a non-empty agent Name (MapAGUIServer throws otherwise).
            Name = "ask-ai",
            ChatOptions = new ChatOptions { Instructions = instructions, Tools = tools },
            UseProvidedChatClientAsIs = true,
            // Agent Skills: ChatClientAgent merges the provider's instructions and load_skill tool
            // into every run, also with UseProvidedChatClientAsIs.
            AIContextProviders = skills is null ? null : [skills],
        };

        return chatClient
            .AsAIAgent(agentOptions)
            .AsBuilder()
            // Spec 046 FR-1 / ADR-014: pre/post hooks. Registered BEFORE the budget so its run middleware
            // is outermost (opens the turn) and its tool hook runs inside the budget's count.
            .UseAgentGuardrails(guardrails, guardrailsLogger)
            // iterationLimit: a model stepping one call at a time reaches the loop's step cap before the
            // call budget; the budget then refuses data calls one step early so the last step answers.
            .UseToolCallBudget(softWarnAt: 10, hardLimit: 15, logger: budgetLogger, iterationLimit: MaxToolLoopIterations)
            .UseStarWarsTopicGuardrail(classifierClient, aiStatus, guardrailLogger)
            .Build();
    }

    async Task<CharacterTimeline?> ReadTimelineAsync(int pageId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CharacterTimelineService>().GetTimelineAsync(pageId, ct);
    }

    /// <summary>
    /// The Ask agent's core system prompt (no playbooks) — see <see cref="AgentPrompts"/> for what
    /// belongs in it. Public so tests and evaluation harnesses read the prompt production uses.
    /// </summary>
    public static string Instructions => AgentPrompts.Ask;
}
